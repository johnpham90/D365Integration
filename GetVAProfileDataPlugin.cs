using Microsoft.Xrm.Sdk;
using System;
using System.Net;

namespace VA.MemberServices.ExternalServices.Plugin.Services.VAProfile
{
    /// <summary>
    /// Custom API: vhacrm_GetVAProfileData
    /// Request:  PatientICN (String)
    /// Response: VAProfileData (String) – raw response from VA Profile service.
    ///
    /// URL pattern: endpoint with {0} replaced by the raw PatientICN value.
    /// Requires OAuth Bearer token, MSP subscription keys, and X-Consumer-UserName header.
    /// </summary>
    public class GetVAProfileDataPlugin : ExternalServicePluginBase
    {
        protected override string ResponseParameterName => "VAProfileData";

        protected override bool RequiresOAuthToken => true;
        protected override bool RequiresMSPKeys => true;
        protected override bool SuppressExceptions => true;

        protected override string EndpointKeyName(IPluginExecutionContext context) => "va_profile_endpoint";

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
            if (context.InputParameters != null && context.InputParameters.Contains("PatientICN"))
                rawValue = context.InputParameters["PatientICN"];

            // If the Custom API parameter was defined as UniqueIdentifier, Dataverse will pass either Guid or EntityReference.
            var icn = rawValue as string;
            if (string.IsNullOrWhiteSpace(icn) && rawValue is Guid g)
                icn = g.ToString();
            if (string.IsNullOrWhiteSpace(icn) && rawValue is EntityReference er)
                icn = er.Id.ToString();

            icn = string.IsNullOrWhiteSpace(icn) ? null : icn.Trim();

            if (string.IsNullOrWhiteSpace(icn))
                throw new InvalidPluginExecutionException("PatientICN is required.");

            // Fast fail if we were accidentally handed the ContactId (or any GUID).
            if (Guid.TryParse(icn, out _))
                throw new InvalidPluginExecutionException("PatientICN was a GUID. Check Custom API parameter mapping and caller payload.");

            if (string.IsNullOrWhiteSpace(endpoint))
                throw new InvalidPluginExecutionException("Endpoint configuration value is missing.");

            if (!endpoint.Contains("{0}"))
                throw new InvalidPluginExecutionException("VA Profile endpoint is not configured with '{0}' placeholder.");

            // URL-encode the ICN in case the endpoint expects it as part of a path/query.
            var finalUrl = endpoint.Replace("{0}", Uri.EscapeDataString(icn));
            return finalUrl;
        }
    }
}
