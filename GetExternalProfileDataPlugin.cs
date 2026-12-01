using Microsoft.Xrm.Sdk;
using System;
using System.Net;

namespace Contoso.MemberServices.ExternalServices.Plugin.Services.ExternalProfile
{
    /// <summary>
    /// Custom API: app_GetExternalProfileData
    /// Request:  PatientId (String)
    /// Response: ExternalProfileData (String) – raw response from the external profile service.
    ///
    /// URL pattern: endpoint with {0} replaced by the raw PatientId value.
    /// Requires OAuth Bearer token, API subscription keys, and X-Consumer-UserName header.
    /// </summary>
    public class GetExternalProfileDataPlugin : ExternalServicePluginBase
    {
        protected override string ResponseParameterName => "ExternalProfileData";

        protected override bool RequiresOAuthToken => true;
        protected override bool RequiresApiKeys => true;
        protected override bool SuppressExceptions => true;

        protected override string EndpointKeyName(IPluginExecutionContext context) => "profile_endpoint";

        protected override string HttpMethod => "POST";
        protected override string AcceptHeader => "application/json";
        protected override string RequestContentType => "application/json";

        protected override void AddCustomHeaders(HttpWebRequest request, IPluginExecutionContext context, IOrganizationService service, ITracingService trace)
        {
            request.Headers["X-Consumer-UserName"] = "MS-CRM";
        }

        protected override string RequestBody(IPluginExecutionContext context) =>
            "{\"bios\":[" +
            //"{\"bioPath\":\"personAttributes.activePrescription\"}," +
            //"{\"bioPath\":\"personAttributes.financialFraud\"}," +
            //"{\"bioPath\":\"personAttributes.fiduciary\"}," +
            //"{\"bioPath\":\"demographics\"}," +
            "{\"bioPath\":\"contactInformation\"}" +
            "]}";
        protected override string BuildUrl(string endpoint, IPluginExecutionContext context)
        {
            // Defensive logging to diagnose swapped/mis-typed parameters.
            object rawValue = null;
            if (context.InputParameters != null && context.InputParameters.Contains("PatientId"))
                rawValue = context.InputParameters["PatientId"];

            // If the Custom API parameter was defined as UniqueIdentifier, Dataverse will pass either Guid or EntityReference.
            var patientId = rawValue as string;
            if (string.IsNullOrWhiteSpace(patientId) && rawValue is Guid g)
                patientId = g.ToString();
            if (string.IsNullOrWhiteSpace(patientId) && rawValue is EntityReference er)
                patientId = er.Id.ToString();

            patientId = string.IsNullOrWhiteSpace(patientId) ? null : patientId.Trim();

            if (string.IsNullOrWhiteSpace(patientId))
                throw new InvalidPluginExecutionException("PatientId is required.");

            // Fast fail if we were accidentally handed the ContactId (or any GUID).
            if (Guid.TryParse(patientId, out _))
                throw new InvalidPluginExecutionException("PatientId was a GUID. Check Custom API parameter mapping and caller payload.");

            if (string.IsNullOrWhiteSpace(endpoint))
                throw new InvalidPluginExecutionException("Endpoint configuration value is missing.");

            if (!endpoint.Contains("{0}"))
                throw new InvalidPluginExecutionException("External profile endpoint is not configured with '{0}' placeholder.");

            // URL-encode the ID in case the endpoint expects it as part of a path/query.
            var finalUrl = endpoint.Replace("{0}", Uri.EscapeDataString(patientId));
            return finalUrl;
        }
    }
}
