using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VA.MemberServices.ExternalServices.Plugin
{
    /// <summary>
    /// Abstract base class for all external-service proxy plugins.
    /// Subclasses implement BuildUrl() and ConfigureRequest() to customise per-service behavior.
    /// All plugins run under system context so user Read privilege on bah_keyvaluepair / mcs_setting
    /// can be removed.
    /// </summary>
    public abstract class ExternalServicePluginBase : IPlugin
    {
        #region Cache infrastructure

        private static readonly ConcurrentDictionary<string, CacheEntry> _kvpCache =
            new ConcurrentDictionary<string, CacheEntry>(StringComparer.OrdinalIgnoreCase);

        private static readonly ConcurrentDictionary<string, CacheEntry> _tokenCache =
            new ConcurrentDictionary<string, CacheEntry>(StringComparer.OrdinalIgnoreCase);

        private static readonly ConcurrentDictionary<string, CacheEntry> _mspCache =
            new ConcurrentDictionary<string, CacheEntry>(StringComparer.OrdinalIgnoreCase);

        private static readonly object _kvpLock = new object();
        private static readonly object _tokenLock = new object();
        private static readonly object _mspLock = new object();

        private const int KvpCacheTTLMinutes = 5;
        private const int TokenPreExpiryMinutes = 5;

        protected const string HttpStatusCodeParameterName = "HttpStatusCode";
        protected const string ErrorMessageParameterName = "ErrorMessage";

        private class CacheEntry
        {
            public string Value { get; set; }
            public DateTime Expiry { get; set; }
        }

        // InvalidPluginExecutionException is sealed, so the real HTTP status code is smuggled
        // through via Exception.Data instead of a dedicated exception subclass.
        protected const string HttpStatusCodeDataKey = "ExternalServiceHttpStatusCode";

        #endregion

        #region Abstract members – subclasses must implement

        /// <summary>
        /// The name of the Custom API output parameter that holds the response string.
        /// </summary>
        protected abstract string ResponseParameterName { get; }

        /// <summary>
        /// Build the full external URL from the endpoint and input parameters.
        /// </summary>
        protected abstract string BuildUrl(string endpoint, IPluginExecutionContext context);

        /// <summary>
        /// Return the bah_keyvaluepair key name for the endpoint URL.
        /// </summary>
        protected abstract string EndpointKeyName(IPluginExecutionContext context);

        /// <summary>
        /// Whether this service requires a Bearer token (OAuth client-credentials).
        /// </summary>
        protected virtual bool RequiresOAuthToken => false;

        /// <summary>
        /// The OAuth resource identifier used when acquiring a token.
        /// Override in subclasses that need a token.
        /// </summary>
        protected virtual string OAuthResource => null;

        /// <summary>
        /// Whether this service requires MSP / APIM subscription-key headers.
        /// </summary>
        protected virtual bool RequiresMSPKeys => false;

        /// <summary>
        /// Opt-in flag to report HTTP failures via output parameters instead of throwing.
        /// Defaults false — existing behavior unchanged for iHUB, ESR, Meds plugins.
        /// </summary>
        protected virtual bool SuppressExceptions => false;

        /// <summary>
        /// Optional hook for subclasses to set additional output parameters after the main call.
        /// </summary>
        protected virtual void PostExecute(IOrganizationService service, IPluginExecutionContext context) { }

        #endregion

        #region HTTP configuration – subclasses can override

        /// <summary>
        /// HTTP method used when calling the external service.
        /// </summary>
        protected virtual string HttpMethod => "GET";

        /// <summary>
        /// Accept header used when calling the external service.
        /// Override in subclasses if a specific Accept value is required.
        /// </summary>
        protected virtual string AcceptHeader => null;

        /// <summary>
        /// Hook for subclasses to add custom HTTP headers to the outbound request.
        /// </summary>
        protected virtual void AddCustomHeaders(HttpWebRequest request, IPluginExecutionContext context) { }

        /// <summary>
        /// Hook for subclasses to add custom HTTP headers to the outbound request.
        /// This overload provides access to system-context Dataverse service and tracing.
        /// </summary>
        protected virtual void AddCustomHeaders(HttpWebRequest request, IPluginExecutionContext context, IOrganizationService service, ITracingService trace)
            => AddCustomHeaders(request, context);

        /// <summary>
        /// Optional request body. Only used when HttpMethod is not GET.
        /// </summary>
        protected virtual string RequestBody(IPluginExecutionContext context) => null;

        /// <summary>
        /// Optional request content-type. Only used when RequestBody is provided.
        /// </summary>
        protected virtual string RequestContentType => "application/x-www-form-urlencoded";

        #endregion

        public void Execute(IServiceProvider serviceProvider)
        {
            var context = (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext));
            var trace = (ITracingService)serviceProvider.GetService(typeof(ITracingService));
            var factory = (IOrganizationServiceFactory)serviceProvider.GetService(typeof(IOrganizationServiceFactory));
            var service = factory.CreateOrganizationService(null); // system context

            try
            {
                // 1. Read endpoint URL from bah_keyvaluepair
                string endpointKey = EndpointKeyName(context);
                string endpoint = GetKVPValue(service, endpointKey, trace);
                if (string.IsNullOrWhiteSpace(endpoint))
                    throw new InvalidPluginExecutionException($"Endpoint key '{endpointKey}' not found in bah_keyvaluepair.");

                // 2. Build the full URL
                string url = BuildUrl(endpoint, context);
                trace.Trace("Target URL: {0}", url);

                // 3. Acquire OAuth token if needed
                string bearerToken = null;
                if (RequiresOAuthToken)
                {
                    bearerToken = GetOAuthToken(service, trace);
                    if (string.IsNullOrWhiteSpace(bearerToken))
                        throw new InvalidPluginExecutionException("Failed to acquire OAuth token.");
                }

                // 4. Get MSP subscription keys if needed
                MSPKeys mspKeys = null;
                if (RequiresMSPKeys)
                {
                    mspKeys = GetMSPKeys(service, trace);
                }

                // 5. Call the external service
                string requestBody = RequestBody(context);
                string responseBody = CallExternalService(url, bearerToken, mspKeys, requestBody, trace, context, service, out int httpStatusCode);

                // 6. Return the response
                context.OutputParameters[ResponseParameterName] = responseBody ?? string.Empty;
                context.OutputParameters[HttpStatusCodeParameterName] = httpStatusCode;

                // 7. Allow subclasses to set additional output parameters
                PostExecute(service, context);
            }
            catch (InvalidPluginExecutionException iex)
            {
                if (SuppressExceptions)
                {
                    trace.Trace("ExternalServicePluginBase: InvalidPluginExecutionException suppressed (SuppressExceptions=true); message={0}", iex.Message);
                    context.OutputParameters[ResponseParameterName] = string.Empty;
                    context.OutputParameters[HttpStatusCodeParameterName] = iex.Data.Contains(HttpStatusCodeDataKey) ? iex.Data[HttpStatusCodeDataKey] : 0;
                    context.OutputParameters[ErrorMessageParameterName] = iex.Message;
                    return;
                }
                throw;
            }
            catch (Exception ex)
            {
                trace.Trace("ExternalServicePluginBase error: {0}", ex.ToString());
                throw new InvalidPluginExecutionException(
                    $"Error calling external service: {ex.Message}", ex);
            }
        }


        #region GetKVPValue – read bah_keyvaluepair with cache

        protected string GetKVPValue(IOrganizationService service, string keyName, ITracingService trace)
        {
            string cacheKey = "kvp_" + keyName;

            if (_kvpCache.TryGetValue(cacheKey, out CacheEntry entry) && entry.Expiry > DateTime.UtcNow)
                return entry.Value;

            lock (_kvpLock)
            {
                if (_kvpCache.TryGetValue(cacheKey, out entry) && entry.Expiry > DateTime.UtcNow)
                    return entry.Value;

                var query = new QueryExpression("bah_keyvaluepair")
                {
                    ColumnSet = new ColumnSet("bah_name_text", "bah_stringvalue_text"),
                    Criteria = new FilterExpression
                    {
                        Conditions =
                        {
                            new ConditionExpression("bah_name_text", ConditionOperator.Equal, keyName)
                        }
                    },
                    TopCount = 1
                };

                var results = service.RetrieveMultiple(query);
                string value = results.Entities.Count > 0
                    ? results.Entities[0].GetAttributeValue<string>("bah_stringvalue_text")
                    : null;

                _kvpCache[cacheKey] = new CacheEntry
                {
                    Value = value,
                    Expiry = DateTime.UtcNow.AddMinutes(KvpCacheTTLMinutes)
                };

                trace.Trace("Cached KVP '{0}'", keyName);
                return value;
            }
        }

        #endregion

        #region GetMSPKeys – read mcs_setting with cache

        protected class MSPKeys
        {
            public string SubscriptionKey { get; set; }
            public string SubscriptionKeyE { get; set; }
            public string SubscriptionKeyS { get; set; }
        }

        protected MSPKeys GetMSPKeys(IOrganizationService service, ITracingService trace)
        {
            const string cacheKey = "msp_keys";

            if (_mspCache.TryGetValue(cacheKey, out CacheEntry entry) && entry.Expiry > DateTime.UtcNow)
                return JsonConvert.DeserializeObject<MSPKeys>(entry.Value);

            lock (_mspLock)
            {
                if (_mspCache.TryGetValue(cacheKey, out entry) && entry.Expiry > DateTime.UtcNow)
                    return JsonConvert.DeserializeObject<MSPKeys>(entry.Value);

                // MSP Settings are stored as discrete columns on the mcs_setting row named "MSP Settings".
                var query = new QueryExpression("mcs_setting")
                {
                    ColumnSet = new ColumnSet(
                        "mcs_name",
                        "vhacrm_ihubsubscriptionkey",
                        "vhacrm_ihubsubscriptionkeye",
                        "vhacrm_ihubsubscriptionkeys",
                        "vhacrm_pluginsecret"),
                    Criteria = new FilterExpression
                    {
                        Conditions =
                        {
                            new ConditionExpression("mcs_name", ConditionOperator.Equal, "MSP Settings")
                        }
                    },
                    TopCount = 1
                };

                var results = service.RetrieveMultiple(query);
                var keys = new MSPKeys();

                if (results.Entities.Count > 0)
                {
                    var entity = results.Entities[0];

                    // Non-prod
                    keys.SubscriptionKey = entity.GetAttributeValue<string>("vhacrm_ihubsubscriptionkey");
                    // Prod
                    keys.SubscriptionKeyE = entity.GetAttributeValue<string>("vhacrm_ihubsubscriptionkeye");
                    keys.SubscriptionKeyS = entity.GetAttributeValue<string>("vhacrm_ihubsubscriptionkeys");

                    // vhacrm_pluginsecret is present on the record but is not used for APIM headers here.
                    // It may be used by other integrations.
                }

                string json = JsonConvert.SerializeObject(keys);
                _mspCache[cacheKey] = new CacheEntry
                {
                    Value = json,
                    Expiry = DateTime.UtcNow.AddMinutes(KvpCacheTTLMinutes)
                };

                trace.Trace("Cached MSP keys");
                return keys;
            }
        }

        #endregion

        #region GetOAuthToken – client-credentials flow with cache

        private string GetOAuthToken(IOrganizationService service, ITracingService trace)
        {
            const string cacheKey = "oauth_token";

            if (_tokenCache.TryGetValue(cacheKey, out CacheEntry entry) && entry.Expiry > DateTime.UtcNow)
                return entry.Value;

            lock (_tokenLock)
            {
                if (_tokenCache.TryGetValue(cacheKey, out entry) && entry.Expiry > DateTime.UtcNow)
                    return entry.Value;

                // Read token credentials from bah_keyvaluepair
                string clientId = GetKVPValue(service, "token_client_id", trace);
                string clientSecret = GetKVPValue(service, "token_client_secret", trace);
                string tenantId = GetKVPValue(service, "token_tenantid", trace);
                string resource = OAuthResource ?? GetKVPValue(service, "token_resource", trace);
                string grantType = GetKVPValue(service, "token_grant_type", trace) ?? "client_credentials";

                // Optional override for sovereign clouds / custom authorities.
                // Prefer token_url if present (matches existing config naming), then token_endpoint.
                string tokenUrlOverride = GetKVPValue(service, "token_url", trace);
                if (string.IsNullOrWhiteSpace(tokenUrlOverride))
                    tokenUrlOverride = GetKVPValue(service, "token_endpoint", trace);

                if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret) ||
                    string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(resource))
                {
                    throw new InvalidPluginExecutionException(
                        "Missing OAuth token credentials in bah_keyvaluepair (token_client_id, token_client_secret, token_tenantid, token_resource)."
                    );
                }

                string tokenEndpoint = !string.IsNullOrWhiteSpace(tokenUrlOverride)
                    ? tokenUrlOverride
                    : $"https://login.microsoftonline.com/{tenantId}/oauth2/token";
                string body = $"grant_type={Uri.EscapeDataString(grantType)}" +
                              $"&client_id={Uri.EscapeDataString(clientId)}" +
                              $"&client_secret={Uri.EscapeDataString(clientSecret)}" +
                              $"&resource={Uri.EscapeDataString(resource)}";

                try
                {
                    var request = (HttpWebRequest)WebRequest.Create(tokenEndpoint);
                    request.Method = "POST";
                    request.ContentType = "application/x-www-form-urlencoded";
                    byte[] bodyBytes = Encoding.UTF8.GetBytes(body);
                    request.ContentLength = bodyBytes.Length;

                    using (var stream = request.GetRequestStream())
                    {
                        stream.Write(bodyBytes, 0, bodyBytes.Length);
                    }

                    string responseBody;
                    using (var response = (HttpWebResponse)request.GetResponse())
                    using (var reader = new StreamReader(response.GetResponseStream()))
                    {
                        responseBody = reader.ReadToEnd();
                    }

                    var tokenResponse = JObject.Parse(responseBody);
                    string accessToken = tokenResponse["access_token"]?.ToString();
                    int expiresIn = tokenResponse["expires_in"]?.Value<int>() ?? 3600;

                    if (string.IsNullOrWhiteSpace(accessToken))
                    {
                        trace.Trace("Token endpoint response did not include access_token. Raw: {0}", responseBody);
                        throw new InvalidPluginExecutionException("OAuth token response did not include access_token.");
                    }

                    // Cache with 5-minute pre-expiry buffer
                    _tokenCache[cacheKey] = new CacheEntry
                    {
                        Value = accessToken,
                        Expiry = DateTime.UtcNow.AddSeconds(expiresIn).AddMinutes(-TokenPreExpiryMinutes)
                    };

                    trace.Trace("Acquired and cached OAuth token, expires in {0}s", expiresIn);
                    return accessToken;
                }
                catch (WebException wex)
                {
                    string errorBody = null;

                    if (wex.Response != null)
                    {
                        using (var reader = new StreamReader(wex.Response.GetResponseStream()))
                        {
                            errorBody = reader.ReadToEnd();
                        }
                    }

                    trace.Trace("OAuth token request failed.");
                    trace.Trace("Token endpoint: {0}", tokenEndpoint);
                    trace.Trace("GrantType: {0}", grantType);
                    trace.Trace("ClientId present: {0}", !string.IsNullOrWhiteSpace(clientId));
                    trace.Trace("ClientSecret present: {0}", !string.IsNullOrWhiteSpace(clientSecret));
                    trace.Trace("TenantId present: {0}", !string.IsNullOrWhiteSpace(tenantId));
                    trace.Trace("Resource present: {0}", !string.IsNullOrWhiteSpace(resource));

                    if (!string.IsNullOrWhiteSpace(errorBody))
                    {
                        trace.Trace("OAuth error body: {0}", errorBody);
                    }

                    throw new InvalidPluginExecutionException(
                        !string.IsNullOrWhiteSpace(errorBody)
                            ? $"OAuth token request failed: {errorBody}"
                            : "OAuth token request failed.",
                        wex);
                }
            }
        }

        #endregion

        #region CallExternalService – HTTP with headers

        protected string CallExternalService(string url, string bearerToken, MSPKeys mspKeys, string requestBody, ITracingService trace, IPluginExecutionContext context, IOrganizationService service, out int httpStatusCode)
        {
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.Method = HttpMethod ?? "GET";

            // Allow either JSON or HTML responses depending on endpoint.
            // Default to JSON unless overridden.
            var accept = AcceptHeader;
            if (string.IsNullOrWhiteSpace(accept))
            {
                // Heuristic: request HTML for iHUB-style endpoints that return raw HTML/markup.
                // Still allow JSON to be returned if the service prefers it.
                bool looksLikeHtmlEndpoint = url.IndexOf("ihub", StringComparison.OrdinalIgnoreCase) >= 0;
                accept = looksLikeHtmlEndpoint ? "text/html,application/json" : "application/json";
            }

            request.Accept = accept;

            // Bearer token
            if (!string.IsNullOrWhiteSpace(bearerToken))
            {
                request.Headers.Add("Authorization", "Bearer " + bearerToken);
            }

            // MSP subscription-key headers
            if (mspKeys != null)
            {
                bool isProd = url.StartsWith("https://prod", StringComparison.OrdinalIgnoreCase);

                if (isProd)
                {
                    // Prod: two separate headers
                    if (!string.IsNullOrWhiteSpace(mspKeys.SubscriptionKeyE))
                        request.Headers.Add("Ocp-Apim-Subscription-Key-E", mspKeys.SubscriptionKeyE);
                    if (!string.IsNullOrWhiteSpace(mspKeys.SubscriptionKeyS))
                        request.Headers.Add("Ocp-Apim-Subscription-Key-S", mspKeys.SubscriptionKeyS);
                }
                else
                {
                    // Non-prod: single header
                    if (!string.IsNullOrWhiteSpace(mspKeys.SubscriptionKey))
                        request.Headers.Add("Ocp-Apim-Subscription-Key", mspKeys.SubscriptionKey);
                }
            }

            // Allow derived plugins to add custom headers.
            AddCustomHeaders(request, context, service, trace);

            // Optional request body
            if (!string.Equals(request.Method, "GET", StringComparison.OrdinalIgnoreCase) && requestBody != null)
            {
                request.ContentType = string.IsNullOrWhiteSpace(RequestContentType)
                    ? "application/x-www-form-urlencoded"
                    : RequestContentType;

                byte[] bodyBytes = Encoding.UTF8.GetBytes(requestBody);
                request.ContentLength = bodyBytes.Length;

                using (var stream = request.GetRequestStream())
                {
                    stream.Write(bodyBytes, 0, bodyBytes.Length);
                }
            }

            trace.Trace("Calling external service...");

            try
            {
                using (var response = (HttpWebResponse)request.GetResponse())
                using (var reader = new StreamReader(response.GetResponseStream()))
                {
                    string responseBody = reader.ReadToEnd();
                    httpStatusCode = (int)response.StatusCode;
                    trace.Trace("Response status: {0}, length: {1}", response.StatusCode, responseBody.Length);
                    return responseBody;
                }
            }
            catch (WebException wex)
            {
                var httpResponse = wex.Response as HttpWebResponse;
                httpStatusCode = httpResponse != null ? (int)httpResponse.StatusCode : 0;

                string errorBody = null;
                if (wex.Response != null)
                {
                    using (var stream = wex.Response.GetResponseStream())
                    {
                        if (stream != null)
                        {
                            using (var reader = new StreamReader(stream))
                            {
                                errorBody = reader.ReadToEnd();
                            }
                        }
                    }
                }

                var statusCode = httpResponse != null ? ((int)httpResponse.StatusCode).ToString() : "(no status)";
                var statusText = httpResponse != null ? httpResponse.StatusCode.ToString() : "(no status)";

                trace.Trace("External call failed.");
                trace.Trace("URL: {0}", url);
                trace.Trace("HTTP Method: {0}", request.Method);
                trace.Trace("HTTP Status: {0} {1}", statusCode, statusText);

                if (httpResponse != null)
                {
                    // Log selected headers that are typically useful.
                    string requestId = httpResponse.Headers["x-ms-service-request-id"];
                    if (!string.IsNullOrWhiteSpace(requestId))
                        trace.Trace("x-ms-service-request-id: {0}", requestId);
                }

                if (!string.IsNullOrWhiteSpace(errorBody))
                {
                    // Limit trace size to stay safe in plugin trace logs.
                    const int maxLen = 3500;
                    string truncated = errorBody.Length > maxLen ? errorBody.Substring(0, maxLen) : errorBody;
                    trace.Trace("Error body (truncated): {0}", truncated);
                }

                var httpEx = new InvalidPluginExecutionException(
                    !string.IsNullOrWhiteSpace(errorBody)
                        ? $"External service returned HTTP {(httpResponse != null ? (int)httpResponse.StatusCode : 0)}: {errorBody}"
                        : $"External service call failed: {wex.Message}",
                    wex);
                httpEx.Data[HttpStatusCodeDataKey] = httpStatusCode;
                throw httpEx;
            }
        }

        #endregion
    }
}
