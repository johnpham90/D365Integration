using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.Json;

namespace VA.MemberServices.ExternalServices.Plugin.Services.VAProfile
{
    /// <summary>
    /// Custom API plugin that applies VA Profile contact information to a Dataverse contact.
    ///
    /// Mappings (high-level):
    /// - Addresses (RESIDENCE -> address1_*, CORRESPONDENCE -> address2_*): lines, city, postal, state/country text,
    ///   state/country lookups, last-updated/effective start, address override, bad address.
    /// - Phones (HOME -> telephone1, MOBILE -> telephone2, WORK -> telephone3): number, last-updated, delivery status (text).
    /// - Email: emailaddress1, last-updated, delivery status (text).
    ///
    /// Tracing policy (production):
    /// - Start/end with operation name and correlation identifiers.
    /// - High-level counts and outcome only.
    /// - WARN prefix for meaningful anomalies.
    /// - No PII (ICN, email, phone, address lines).
    /// </summary>
    public class ApplyVAProfileToContact : IPlugin
    {
        public void Execute(IServiceProvider serviceProvider)
        {
            var context = (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext));
            var serviceFactory = (IOrganizationServiceFactory)serviceProvider.GetService(typeof(IOrganizationServiceFactory));
            var service = serviceFactory.CreateOrganizationService(null); // system context – full privileges
            var tracingService = (ITracingService)serviceProvider.GetService(typeof(ITracingService));

            context.OutputParameters["Success"] = false;
            context.OutputParameters["ErrorMessage"] = string.Empty;

            var sw = Stopwatch.StartNew();

            tracingService.Trace(
                $"ApplyVAProfileToContact started; CorrelationId={context.CorrelationId}; RequestId={context.RequestId}; Depth={context.Depth}; MessageName={context.MessageName}");

            try
            {
                // Guard: only execute when invoked directly as this Custom API.
                // MessageName check is depth-agnostic, allowing calls from other plugins at any depth.
                if (!string.Equals(context.MessageName, "vhacrm_ApplyVAProfileToContact", StringComparison.OrdinalIgnoreCase))
                {
                    tracingService.Trace($"WARN ApplyVAProfileToContact: unexpected MessageName={context.MessageName}; skipping");
                    context.OutputParameters["Success"] = true;
                    return;
                }

                // Resolve inputs
                Guid contactId;
                string patientICN;
                try
                {
                    contactId = GetRequiredGuidInput(context, "ContactId");
                    patientICN = GetRequiredStringInput(context, "PatientICN", tracingService);
                }
                catch (InvalidPluginExecutionException inputEx)
                {
                    Fail(context, tracingService, sw, inputEx.Message, inputEx);
                    return;
                }

                tracingService.Trace($"ApplyVAProfileToContact: inputs validated; ContactId={contactId}");

                if (!ValidateContactExists(service, contactId, tracingService))
                {
                    Fail(context, tracingService, sw, $"Contact {contactId} does not exist or is not accessible");
                    return;
                }

                // Retrieve VA Profile data
                VAProfileResponse vaProfileData;
                try
                {
                    vaProfileData = GetVAProfileData(service, contactId, patientICN, tracingService, context);
                }
                catch (InvalidPluginExecutionException profileEx)
                {
                    Fail(context, tracingService, sw, profileEx.Message, profileEx);
                    return;
                }

                if (vaProfileData == null)
                {
                    Fail(context, tracingService, sw, "VA Profile data not found");
                    return;
                }

                var addrCount = vaProfileData.ContactInformation?.Addresses?.Length ?? 0;
                var phoneCount = vaProfileData.ContactInformation?.Telephones?.Length ?? 0;
                var emailCount = vaProfileData.ContactInformation?.Emails?.Length ?? 0;
                tracingService.Trace($"ApplyVAProfileToContact: VA Profile retrieved; addresses={addrCount}; phones={phoneCount}; emails={emailCount}");

                // Build contact update
                var contact = new Entity("contact", contactId);
                var stateCache = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
                var countryCache = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);

                VAProfileContactMapper.MapAddress(vaProfileData, "RESIDENCE", contact, service, tracingService, stateCache, countryCache);
                VAProfileContactMapper.MapAddress(vaProfileData, "CORRESPONDENCE", contact, service, tracingService, stateCache, countryCache);
                VAProfileContactMapper.MapPhone(vaProfileData, "HOME", contact, "telephone1", tracingService);
                VAProfileContactMapper.MapPhone(vaProfileData, "MOBILE", contact, "telephone2", tracingService);
                VAProfileContactMapper.MapPhone(vaProfileData, "WORK", contact, "telephone3", tracingService);
                VAProfileContactMapper.MapEmail(vaProfileData, contact, tracingService);

                tracingService.Trace($"ApplyVAProfileToContact: mapping complete; attributeCount={contact.Attributes.Count}");

                if (contact.Attributes.Count > 0)
                {
                    var updateRequest = new UpdateRequest { Target = contact };
                    updateRequest.Parameters["BypassCustomPluginExecution"] = true;
                    service.Execute(updateRequest);

                    // Stamp sync time only after the main update succeeds
                    var syncUpdate = new Entity("contact", contactId);
                    syncUpdate["vhacrm_lastvaprofilesynctime"] = DateTime.UtcNow;
                    var syncRequest = new UpdateRequest { Target = syncUpdate };
                    syncRequest.Parameters["BypassCustomPluginExecution"] = true;
                    service.Execute(syncRequest);
                }
                else
                {
                    tracingService.Trace("WARN ApplyVAProfileToContact: no attributes mapped; contact update skipped");
                }

                sw.Stop();
                context.OutputParameters["Success"] = true;
                context.OutputParameters["ErrorMessage"] = string.Empty;
                tracingService.Trace($"ApplyVAProfileToContact success; elapsedMs={sw.ElapsedMilliseconds}");
            }
            catch (InvalidPluginExecutionException ipex)
            {
                Fail(context, tracingService, sw, ipex.Message, ipex);
            }
            catch (Exception ex)
            {
                Fail(context, tracingService, sw, "Unhandled exception", ex);
            }
        }

        /// <summary>
        /// Consistent soft-fail helper. Sets output parameters and traces the failure.
        /// Never throws — callers should return after calling this.
        /// </summary>
        private static void Fail(IPluginExecutionContext context, ITracingService trace, Stopwatch sw, string message, Exception ex = null)
        {
            sw.Stop();
            if (ex != null)
                trace.Trace($"ApplyVAProfileToContact failed; message={message}; exType={ex.GetType().FullName}; detail={ex.Message}; elapsedMs={sw.ElapsedMilliseconds}");
            else
                trace.Trace($"ApplyVAProfileToContact failed; message={message}; elapsedMs={sw.ElapsedMilliseconds}");

            context.OutputParameters["Success"] = false;
            context.OutputParameters["ErrorMessage"] = message;
        }

        private static Guid GetRequiredGuidInput(IPluginExecutionContext context, string name)
        {
            if (context?.InputParameters == null || !context.InputParameters.Contains(name) || context.InputParameters[name] == null)
                throw new InvalidPluginExecutionException($"{name} is required.");

            var val = context.InputParameters[name];

            if (val is Guid guid)
                return guid;

            if (val is string s && Guid.TryParse(s, out guid))
                return guid;

            if (val is EntityReference er)
                throw new InvalidPluginExecutionException($"{name} is EntityReference ({er.LogicalName}, {er.Id}). Custom API parameter type must be Guid, not EntityReference.");

            if (val is EntityCollection)
                throw new InvalidPluginExecutionException($"{name} is EntityCollection. Custom API parameter type must be Guid, not EntityCollection.");

            throw new InvalidPluginExecutionException($"{name} must be a Guid. Got type: {val.GetType().FullName}");
        }

        private static string GetRequiredStringInput(IPluginExecutionContext context, string name, ITracingService trace)
        {
            if (context?.InputParameters == null || !context.InputParameters.Contains(name) || context.InputParameters[name] == null)
                throw new InvalidPluginExecutionException($"{name} is required.");

            var raw = context.InputParameters[name];

            if (raw is EntityReference er)
            {
                trace.Trace($"WARN {name}: received EntityReference ({er.LogicalName}, {er.Id}) — expected String");
                throw new InvalidPluginExecutionException($"{name} is EntityReference ({er.LogicalName}, {er.Id}). Must be String. Check Custom API parameter type.");
            }

            if (raw is Guid g)
            {
                trace.Trace($"WARN {name}: received Guid ({g}) — expected String");
                throw new InvalidPluginExecutionException($"{name} is Guid ({g}). Must be String. Check Custom API parameter type or caller payload.");
            }

            var value = (raw as string)?.Trim();
            if (string.IsNullOrWhiteSpace(value))
                throw new InvalidPluginExecutionException($"{name} is required.");

            return value;
        }

        // Sentinel values written to vhacrm_vaprofilelaststatuscode when the HTTP transport
        // succeeded but no usable profile came back. Negative so they can never collide with a
        // real HTTP status code, and so a retry sweeper can tell them apart from a genuine 200.
        private const int StatusNoResponseBody = -1;   // VAProfileData empty or missing
        private const int StatusMalformedBody = -2;    // deserialization failed, or envelope was null
        private const int StatusApplicationError = -3; // envelope.ErrorOccurred == true
        private const int StatusNoProfileData = -4;    // envelope parsed but Profile was null

        private VAProfileResponse GetVAProfileData(IOrganizationService service, Guid contactId, string icn, ITracingService tracingService, IPluginExecutionContext pluginContext)
        {
            if (string.IsNullOrWhiteSpace(icn))
                throw new InvalidPluginExecutionException("PatientICN is required.");

            // Absent, null, or a non-bool all mean "not the retry sweep", which is the safe
            // default: an unaware caller re-opens the retry budget rather than silently losing it.
            var isRetry = pluginContext?.InputParameters != null
                          && pluginContext.InputParameters.Contains("IsRetry")
                          && pluginContext.InputParameters["IsRetry"] is bool retryFlag
                          && retryFlag;

            var request = new OrganizationRequest("vhacrm_GetVAProfileData");
            request.Parameters["PatientICN"] = icn;

            var response = service.Execute(request);

            int? httpStatusCode = null;
            string errorMessage = null;

            if (response.Results.Contains("HttpStatusCode") && response.Results["HttpStatusCode"] != null)
            {
                if (int.TryParse(response.Results["HttpStatusCode"].ToString(), out int statusCode))
                    httpStatusCode = statusCode;
            }

            if (response.Results.Contains("ErrorMessage") && response.Results["ErrorMessage"] != null)
                errorMessage = response.Results["ErrorMessage"] as string;

            // The value actually persisted. Starts as the raw HTTP status and is narrowed to a
            // sentinel by whichever exit path is taken, then recorded exactly once in the finally
            // so that every return and throw below is covered.
            int? recordedStatus = httpStatusCode;

            try
            {
                if (httpStatusCode.HasValue)
                {
                    var outcome = ClassifyOutcome(httpStatusCode);

                    if (outcome == VAProfileSyncOutcome.Success)
                    {
                        tracingService.Trace($"GetVAProfileData: HTTP {httpStatusCode} (success)");
                    }
                    else if (outcome == VAProfileSyncOutcome.TransientFailure)
                    {
                        var msg = $"VA Profile API returned HTTP {httpStatusCode} (transient failure). " + (errorMessage ?? "See trace for details");
                        tracingService.Trace($"GetVAProfileData: {msg}");
                        throw new InvalidPluginExecutionException(msg);
                    }
                    else if (outcome == VAProfileSyncOutcome.PermanentFailure)
                    {
                        var msg = $"VA Profile API returned HTTP {httpStatusCode} (permanent failure). " + (errorMessage ?? "See trace for details");
                        tracingService.Trace($"GetVAProfileData: {msg}");
                        throw new InvalidPluginExecutionException(msg);
                    }
                    else
                    {
                        // Unknown = transport failure (no HTTP response received), not a genuine success.
                        var msg = $"VA Profile API call failed with no HTTP response (transport failure). " + (errorMessage ?? "See trace for details");
                        tracingService.Trace($"GetVAProfileData: {msg}");
                        throw new InvalidPluginExecutionException(msg);
                    }
                }

                var raw = response.Results.Contains("VAProfileData")
                    ? response.Results["VAProfileData"] as string
                    : null;

                if (raw == null && response.Results.Contains("VAProfileData") && response.Results["VAProfileData"] != null)
                    tracingService.Trace($"WARN GetVAProfileData: VAProfileData key is not a string; actualType={response.Results["VAProfileData"].GetType().FullName}");

                if (string.IsNullOrWhiteSpace(raw))
                {
                    recordedStatus = StatusNoResponseBody;
                    tracingService.Trace("WARN GetVAProfileData: no response body returned");
                    return null;
                }

                VAProfileEnvelope envelope;
                try
                {
                    envelope = JsonSerializer.Deserialize<VAProfileEnvelope>(raw, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                }
                catch (Exception ex)
                {
                    recordedStatus = StatusMalformedBody;
                    tracingService.Trace($"WARN GetVAProfileData: failed to deserialize envelope; error={ex.Message}");
                    throw;
                }

                if (envelope == null)
                {
                    recordedStatus = StatusMalformedBody;
                    tracingService.Trace("WARN GetVAProfileData: envelope deserialized to null");
                    return null;
                }

                if (envelope.Body != null)
                    envelope = envelope.Body;

                // HttpStatusCode is EIS's status, not VA Profile's. EIS terminates the backend
                // response and re-emits its own, so a backend failure can surface as a wire 200.
                // Whenever the envelope carries backendStatus, prefer it: it is the only
                // machine-readable view of what VA Profile actually returned. Applies to the
                // success path too, so the persisted value has one consistent meaning.
                if (envelope.BackendStatus.HasValue)
                {
                    if (envelope.BackendStatus != httpStatusCode)
                        tracingService.Trace(
                            $"GetVAProfileData: status divergence; eisStatus={httpStatusCode}; " +
                            $"backendStatus={envelope.BackendStatus}. Recording backendStatus.");

                    recordedStatus = envelope.BackendStatus;
                }

                if (envelope.ErrorOccurred)
                {
                    var firstMessage = envelope.Data?.Messages != null && envelope.Data.Messages.Length > 0
                        ? envelope.Data.Messages[0]
                        : null;

                    var msg = firstMessage?.Text ?? "VA Profile returned an error.";

                    // EIS reports the true backend status inside the envelope, so classify on that.
                    // A throttled backend (429) is then treated as transient rather than a generic
                    // application error, and lands in the same retry bucket as a wire-level 429.
                    // Guard against a 2xx backendStatus paired with errorOccurred=true: the two
                    // fields are not guaranteed to agree, and stamping a success code on a failure
                    // would make the record invisible to the retry sweeper.
                    var backendOutcome = ClassifyOutcome(envelope.BackendStatus);

                    recordedStatus = backendOutcome == VAProfileSyncOutcome.Success
                        ? StatusApplicationError
                        : envelope.BackendStatus ?? StatusApplicationError;

                    tracingService.Trace(
                        $"WARN GetVAProfileData: VA Profile API error; backendStatus={envelope.BackendStatus}; " +
                        $"outcome={backendOutcome}; code={firstMessage?.Code}; key={firstMessage?.Key}; " +
                        $"severity={firstMessage?.Severity}; message={msg}");

                    throw new InvalidPluginExecutionException(msg);
                }

                var profile = envelope.Data?.Profile;
                if (profile == null)
                {
                    recordedStatus = StatusNoProfileData;
                    tracingService.Trace("WARN GetVAProfileData: envelope contained no profile data");
                }

                return profile;
            }
            finally
            {
                // Surfaced to the caller (Cloud Flow) as well as persisted to the contact, so a
                // retry sweeper can branch on the status without re-reading the record. Set here
                // rather than at each exit point because most of them leave by throwing.
                if (pluginContext != null && recordedStatus.HasValue)
                    pluginContext.OutputParameters["HttpStatusCode"] = recordedStatus.Value;

                RecordSyncAttempt(service, contactId, recordedStatus, isRetry, tracingService);
            }
        }

        private static bool ValidateContactExists(IOrganizationService service, Guid contactId, ITracingService tracingService)
        {
            try
            {
                var query = new QueryExpression("contact")
                {
                    ColumnSet = new ColumnSet("contactid"),
                    Criteria = new FilterExpression(),
                    TopCount = 1
                };
                query.Criteria.AddCondition("contactid", ConditionOperator.Equal, contactId);

                var results = service.RetrieveMultiple(query);
                return results.Entities.Count > 0;
            }
            catch (Exception ex)
            {
                tracingService.Trace($"WARN ValidateContactExists: query failed; error={ex.Message}");
                return false;
            }
        }

        private enum VAProfileSyncOutcome
        {
            Success,
            TransientFailure,
            PermanentFailure,
            Unknown
        }

        private static VAProfileSyncOutcome ClassifyOutcome(int? httpStatusCode)
        {
            if (httpStatusCode == null || httpStatusCode == 0)
                return VAProfileSyncOutcome.Unknown;

            if (httpStatusCode >= 200 && httpStatusCode < 300)
                return VAProfileSyncOutcome.Success;

            // Retryable 4xx codes must be checked before the general 4xx range below,
            // otherwise 429 would be classified permanent and never retried.
            if (httpStatusCode == 408 || httpStatusCode == 429)
                return VAProfileSyncOutcome.TransientFailure;

            if (httpStatusCode >= 400 && httpStatusCode < 500)
                return VAProfileSyncOutcome.PermanentFailure;

            // All 5xx are treated as transient, including 502/503/504.
            if (httpStatusCode >= 500)
                return VAProfileSyncOutcome.TransientFailure;

            return VAProfileSyncOutcome.Unknown;
        }

        private static void RecordSyncAttempt(IOrganizationService service, Guid contactId, int? httpStatusCode, bool isRetry, ITracingService trace)
        {
            try
            {
                var update = new Entity("contact", contactId);
                update["vhacrm_vaprofilelaststatuscode"] = httpStatusCode;
                update["vhacrm_vaprofilelastattempttime"] = DateTime.UtcNow;

                // Any caller other than the sweep is a deliberate request, so it re-opens the
                // retry budget regardless of outcome — a throttled request still needs retrying.
                if (!isRetry)
                    update["vhacrm_vaprofileretrycount"] = 0;

                var request = new UpdateRequest { Target = update };
                request.Parameters["BypassCustomPluginExecution"] = true;
                service.Execute(request);

                trace.Trace($"RecordSyncAttempt: statusCode={httpStatusCode}; isRetry={isRetry}; updated contact {contactId}");
            }
            catch (Exception ex)
            {
                trace.Trace($"WARN RecordSyncAttempt: failed to record sync attempt; error={ex.Message}");
            }
        }
    }
}