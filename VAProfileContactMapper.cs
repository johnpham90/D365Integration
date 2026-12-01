using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using System;
using System.Collections.Generic;

namespace VA.MemberServices.ExternalServices.Plugin.Services.VAProfile
{
    /// <summary>
    /// All field-to-entity mapping logic for VA Profile data.
    /// Pure data transformation � no plugin context dependency.
    /// </summary>
    internal static class VAProfileContactMapper
    {
        /// <summary>
        /// Resolves CRM field names for RESIDENCE vs CORRESPONDENCE address groups.
        /// Kept here intentionally: single-use by MapAddress only.
        /// Extract to its own file only if reused elsewhere.
        /// </summary>
        private readonly struct AddressFieldNames
        {
            public readonly string LastUpdated;
            public readonly string EffectiveStart;
            public readonly string AddressOverride;
            public readonly string BadAddress;
            public readonly string Zip5;
            public readonly string Zip4;
            public readonly string StateLookup;
            public readonly string ProvinceLookup;
            public readonly string CountryLookup;
            public readonly string AddressPrefix;

            private AddressFieldNames(string addressPrefix, string lastUpdated, string effectiveStart,
                string addressOverride, string badAddress, string zip5, string zip4,
                string stateLookup, string provinceLookup, string countryLookup)
            {
                AddressPrefix = addressPrefix;
                LastUpdated = lastUpdated;
                EffectiveStart = effectiveStart;
                AddressOverride = addressOverride;
                BadAddress = badAddress;
                Zip5 = zip5;
                Zip4 = zip4;
                StateLookup = stateLookup;
                ProvinceLookup = provinceLookup;
                CountryLookup = countryLookup;
            }

            public static AddressFieldNames ForPOU(string purposeOfUse)
            {
                if (string.Equals(purposeOfUse, "RESIDENCE", StringComparison.OrdinalIgnoreCase))
                {
                    return new AddressFieldNames("address1_",
                        "vhacrm_address1lastupdated", "vhacrm_address1effectivestartdate",
                        "vhacrm_address1addressoveride", "vhacrm_address1badaddress",
                        "vhacrm_address1zipcode5", "vhacrm_address1zipcode4",
                        "vhacrm_address1_stateid", "vhacrm_address1province","vhacrm_address1_countryid");
                }

                return new AddressFieldNames("address2_",
                    "vhacrm_address2lastupdated", "vhacrm_address2effectivestartdate",
                    "vhacrm_address2addressoveride", "vhacrm_address2badaddress",
                    "vhacrm_address2zipcode5", "vhacrm_address2zipcode4",
                    "vhacrm_address2_state_stateid", "vhacrm_address2province", "vhacrm_address2country");
            }
        }

        public static void MapAddress(
            VAProfileResponse profile,
            string purposeOfUse,
            Entity contact,
            IOrganizationService service,
            ITracingService tracingService,
            Dictionary<string, Guid> stateCache,
            Dictionary<string, Guid> countryCache)
        {
            var f = AddressFieldNames.ForPOU(purposeOfUse);

            // Always clear the entire group first to remove stale data
            ClearGroup(contact,
                new[]
                {
                    f.LastUpdated, f.EffectiveStart,
                    f.AddressOverride, f.BadAddress,
                    $"{f.AddressPrefix}line1", $"{f.AddressPrefix}line2", $"{f.AddressPrefix}line3",
                    $"{f.AddressPrefix}city", $"{f.AddressPrefix}postalcode",
                    f.Zip5, f.Zip4,
                    f.StateLookup,
                    f.ProvinceLookup,
                    f.CountryLookup
                });

            tracingService.Trace($"MapAddress [{purposeOfUse}]: Cleared group fields");

            var address = FindAddressByPOU(profile, purposeOfUse);
            if (address == null)
            {
                tracingService.Trace($"MapAddress: No {purposeOfUse} address found, stale data cleared");
                return;
            }

            tracingService.Trace($"MapAddress: Found {purposeOfUse} address, mapping values");

            // Dates
            if (address.UpdateDate.HasValue)
                contact[f.LastUpdated] = address.UpdateDate.Value;
            if (address.EffectiveStartDate.HasValue)
                contact[f.EffectiveStart] = address.EffectiveStartDate.Value;

            // Boolean flags: use source value when provided, null when missing
            contact[f.AddressOverride] = address.AddressOverride;
            tracingService.Trace($"MapAddress [{purposeOfUse}]: Set {f.AddressOverride}={address.AddressOverride?.ToString() ?? "null"} (source {(address.AddressOverride.HasValue ? "provided" : "not provided")})");

            contact[f.BadAddress] = address.BadAddress;
            tracingService.Trace($"MapAddress [{purposeOfUse}]: Set {f.BadAddress}={address.BadAddress?.ToString() ?? "null"} (source {(address.BadAddress.HasValue ? "provided" : "not provided")})");

            // Standard OOB address fields
            if (!string.IsNullOrEmpty(address.AddressLine1))
                contact[$"{f.AddressPrefix}line1"] = address.AddressLine1;
            if (!string.IsNullOrEmpty(address.AddressLine2))
                contact[$"{f.AddressPrefix}line2"] = address.AddressLine2;
            if (!string.IsNullOrEmpty(address.AddressLine3))
                contact[$"{f.AddressPrefix}line3"] = address.AddressLine3;
            if (!string.IsNullOrEmpty(address.CityName))
                contact[$"{f.AddressPrefix}city"] = address.CityName;

            // Postal code mapping
            var zip5 = string.IsNullOrWhiteSpace(address.ZipCode5) ? null : address.ZipCode5.Trim();
            var zip4 = string.IsNullOrWhiteSpace(address.ZipCode4) ? null : address.ZipCode4.Trim();
            var intlPostal = string.IsNullOrWhiteSpace(address.IntPostalCode) ? null : address.IntPostalCode.Trim();

            tracingService.Trace($"MapAddress [{purposeOfUse}]: HasZip5={!string.IsNullOrWhiteSpace(zip5)}, HasZip4={!string.IsNullOrWhiteSpace(zip4)}, HasIntlPostal={!string.IsNullOrWhiteSpace(intlPostal)}");

            if (!string.IsNullOrWhiteSpace(zip5))
            {
                contact[f.Zip5] = zip5;
                if (!string.IsNullOrWhiteSpace(zip4))
                    contact[f.Zip4] = zip4;
            }

            if (!string.IsNullOrWhiteSpace(intlPostal))
            {
                contact[$"{f.AddressPrefix}postalcode"] = intlPostal;
            }
            else if (!string.IsNullOrWhiteSpace(zip5))
            {
                contact[$"{f.AddressPrefix}postalcode"] = !string.IsNullOrWhiteSpace(zip4)
                    ? $"{zip5}-{zip4}"
                    : zip5;
            }

            // State / Province / Country values
            var stateName = address.State?.StateName;
            var stateCode = address.State?.StateCode;
            var provinceName = address.Province?.ProvinceName;
            var provinceCode = address.Province?.ProvinceCode;
            var countryName = address.Country?.CountryName;
            var countryCodeFIPS = address.Country?.CountryCodeFIPS;
            var countryCodeISO2 = address.Country?.CountryCodeISO2;
            var countryCodeISO3 = address.Country?.CountryCodeISO3;

            tracingService.Trace($"MapAddress [{purposeOfUse}]: HasStateName={!string.IsNullOrWhiteSpace(stateName)}, HasStateCode={!string.IsNullOrWhiteSpace(stateCode)}");
            tracingService.Trace($"MapAddress [{purposeOfUse}]: HasProvinceName={!string.IsNullOrWhiteSpace(provinceName)}, HasProvinceCode={!string.IsNullOrWhiteSpace(provinceCode)}");
            tracingService.Trace($"MapAddress [{purposeOfUse}]: HasCountryName={!string.IsNullOrWhiteSpace(countryName)}, HasCountryCodeISO2={!string.IsNullOrWhiteSpace(countryCodeISO2)}, HasCountryCodeFIPS={!string.IsNullOrWhiteSpace(countryCodeFIPS)}");

            // Country lookup: primary = match vhacrm_name on countryName;
            // fallbacks = ISO2 -> FIPS -> ISO3 code lookups against their respective CRM fields
            Guid countryId = Guid.Empty;

            if (!string.IsNullOrWhiteSpace(countryName))
            {
                countryId = ResolveCachedLookup(countryCache, countryName, service, tracingService,
                    "vhacrm_country", "vhacrm_countryid", "vhacrm_countries", "vhacrm_countryid");
            }

            if (countryId == Guid.Empty && !string.IsNullOrWhiteSpace(countryCodeISO2))
            {
                tracingService.Trace($"MapAddress [{purposeOfUse}]: Country name lookup missed, trying countryCodeISO2 fallback");
                countryId = ResolveCachedLookupByCountryCode(countryCache, countryCodeISO2, "vhacrm_countrycodeiso2", service, tracingService);
            }

            if (countryId == Guid.Empty && !string.IsNullOrWhiteSpace(countryCodeFIPS))
            {
                tracingService.Trace($"MapAddress [{purposeOfUse}]: Country ISO2 lookup missed, trying countryCodeFIPS fallback");
                countryId = ResolveCachedLookupByCountryCode(countryCache, countryCodeFIPS, "vhacrm_countrycodefips", service, tracingService);
            }

            if (countryId == Guid.Empty && !string.IsNullOrWhiteSpace(countryCodeISO3))
            {
                tracingService.Trace($"MapAddress [{purposeOfUse}]: Country FIPS lookup missed, trying countryCodeISO3 fallback");
                countryId = ResolveCachedLookupByCountryCode(countryCache, countryCodeISO3, "vhacrm_countrycodeiso3", service, tracingService);
            }

            if (countryId != Guid.Empty)
            {
                contact[f.CountryLookup] = new EntityReference("vhacrm_country", countryId);
                tracingService.Trace($"MapAddress: Set country lookup {f.CountryLookup} for {purposeOfUse}");
            }
            else
            {
                tracingService.Trace($"MapAddress: Country lookup not resolved for {purposeOfUse}. HasCountryName={!string.IsNullOrWhiteSpace(countryName)}, HasCountryCodeISO2={!string.IsNullOrWhiteSpace(countryCodeISO2)}, HasCountryCodeFIPS={!string.IsNullOrWhiteSpace(countryCodeFIPS)}, HasCountryCodeISO3={!string.IsNullOrWhiteSpace(countryCodeISO3)}");
            }

            // State lookup: primary = match vhacrm_name on stateName;
            // fallback = match vhacrm_abbreviation_text on stateCode when name lookup misses (e.g. "TX", "VA")
            Guid stateId = Guid.Empty;

            if (!string.IsNullOrWhiteSpace(stateName))
            {
                stateId = ResolveCachedLookup(stateCache, stateName, service, tracingService,
                    "vhacrm_state", "vhacrm_stateid", "vhacrm_states", "vhacrm_stateid");
            }

            if (stateId == Guid.Empty && !string.IsNullOrWhiteSpace(stateCode))
            {
                tracingService.Trace($"MapAddress [{purposeOfUse}]: State name lookup missed, trying abbreviation fallback for stateCode");
                stateId = ResolveCachedLookupByAbbreviation(stateCache, stateCode, service, tracingService,
                    "vhacrm_state", "vhacrm_stateid");
            }

            if (stateId != Guid.Empty)
            {
                contact[f.StateLookup] = new EntityReference("vhacrm_state", stateId);
                tracingService.Trace($"MapAddress: Set state lookup {f.StateLookup} for {purposeOfUse}");
            }
            else
            {
                tracingService.Trace($"MapAddress: State lookup not resolved for {purposeOfUse}. HasStateName={!string.IsNullOrWhiteSpace(stateName)}, HasStateCode={!string.IsNullOrWhiteSpace(stateCode)}");
            }

            // Province (text field): prefer name, fall back to code
            if (!string.IsNullOrWhiteSpace(provinceName))
            {
                contact[f.ProvinceLookup] = provinceName;
                tracingService.Trace($"MapAddress: Set province {f.ProvinceLookup}='{provinceName}' for {purposeOfUse}");
            }
            else if (!string.IsNullOrWhiteSpace(provinceCode))
            {
                contact[f.ProvinceLookup] = provinceCode;
                tracingService.Trace($"MapAddress: Set province {f.ProvinceLookup}='{provinceCode}' (code fallback) for {purposeOfUse}");
            }
            else
            {
                tracingService.Trace($"MapAddress: No province data for {purposeOfUse}");
            }
        }

        public static void MapPhone(VAProfileResponse profile, string phoneType, Entity contact, string fieldName, ITracingService tracingService)
        {
            // Resolve group field names
            string lastUpdatedFieldName = null;
            string deliveryStatusFieldName = null;
            string countryCodeFieldName = null;
            string extensionFieldName = null;
            string internationalIndicatorFieldName = null;

            if (string.Equals(fieldName, "telephone1", StringComparison.OrdinalIgnoreCase))
            {
                lastUpdatedFieldName = "vhacrm_telephone1lastupdated";
                deliveryStatusFieldName = "vhacrm_telephone1deliverystatus";
                countryCodeFieldName = "vhacrm_telephone1countrycode";
                extensionFieldName = "vhacrm_telephone1extension";
                internationalIndicatorFieldName = "vhacrm_telephone1internationalindicator";
            }
            else if (string.Equals(fieldName, "telephone2", StringComparison.OrdinalIgnoreCase))
            {
                lastUpdatedFieldName = "vhacrm_telephone2lastupdated";
                deliveryStatusFieldName = "vhacrm_telephone2deliverystatus";
                countryCodeFieldName = "vhacrm_telephone2countrycode";
                extensionFieldName = "vhacrm_telephone2extension";
                internationalIndicatorFieldName = "vhacrm_telephone2internationalindicator";
            }
            else if (string.Equals(fieldName, "telephone3", StringComparison.OrdinalIgnoreCase))
            {
                lastUpdatedFieldName = "vhacrm_telephone3lastupdated";
                deliveryStatusFieldName = "vhacrm_telephone3deliverystatus";
                countryCodeFieldName = "vhacrm_telephone3countrycode";
                extensionFieldName = "vhacrm_telephone3extension";
                internationalIndicatorFieldName = "vhacrm_telephone3internationalindicator";
            }

            // Always clear the phone group first to remove stale data
            contact[fieldName] = null;
            if (lastUpdatedFieldName != null) contact[lastUpdatedFieldName] = null;
            if (deliveryStatusFieldName != null) contact[deliveryStatusFieldName] = null;
            if (countryCodeFieldName != null) contact[countryCodeFieldName] = null;
            if (extensionFieldName != null) contact[extensionFieldName] = null;
            if (internationalIndicatorFieldName != null) contact[internationalIndicatorFieldName] = null;
            tracingService.Trace($"MapPhone [{phoneType}]: Cleared group fields ({fieldName}, {lastUpdatedFieldName}, {deliveryStatusFieldName}, {countryCodeFieldName}, {extensionFieldName}, {internationalIndicatorFieldName})");

            var phone = FindPhoneByType(profile, phoneType);
            if (phone == null)
            {
                tracingService.Trace($"MapPhone: No {phoneType} phone found, stale data cleared");
                return;
            }

            tracingService.Trace($"MapPhone: Found {phoneType} phone, mapping values");

            // Map values from source
            var areaCode = phone.AreaCode ?? string.Empty;
            var number = phone.PhoneNumber ?? string.Empty;
            var combined = (areaCode + number).Trim();
            tracingService.Trace($"MapPhone [{phoneType}]: AreaCode='{areaCode}', PhoneNumber='{number}', Combined='{combined}'");
            if (!string.IsNullOrWhiteSpace(combined))
                contact[fieldName] = combined;

            if (!string.IsNullOrWhiteSpace(lastUpdatedFieldName))
            {
                var dt = phone.UpdateDate ?? phone.EffectiveStartDate;
                tracingService.Trace($"MapPhone [{phoneType}]: UpdateDate={phone.UpdateDate}, EffectiveStartDate={phone.EffectiveStartDate}, Using={dt}");
                if (dt.HasValue)
                {
                    contact[lastUpdatedFieldName] = dt.Value;
                    tracingService.Trace($"MapPhone [{phoneType}]: Set {lastUpdatedFieldName} = {dt.Value:O}");
                }
            }

            // Country code
            if (countryCodeFieldName != null && !string.IsNullOrWhiteSpace(phone.CountryCode))
            {
                contact[countryCodeFieldName] = phone.CountryCode;
                tracingService.Trace($"MapPhone [{phoneType}]: Set {countryCodeFieldName} = '{phone.CountryCode}'");
            }

            // Extension
            if (extensionFieldName != null && !string.IsNullOrWhiteSpace(phone.Extension))
            {
                contact[extensionFieldName] = phone.Extension;
                tracingService.Trace($"MapPhone [{phoneType}]: Set {extensionFieldName}");
            }

            // International indicator
            if (internationalIndicatorFieldName != null)
            {
                contact[internationalIndicatorFieldName] = phone.InternationalIndicator;
                tracingService.Trace($"MapPhone [{phoneType}]: Set {internationalIndicatorFieldName} = {phone.InternationalIndicator?.ToString() ?? "null"}");
            }

            tracingService.Trace($"MapPhone [{phoneType}]: PhoneDeliveryBio is {(phone.PhoneDeliveryBio == null ? "NULL" : "present")}");
            var rawDeliveryStatus = phone.PhoneDeliveryBio?.DeliveryStatus;
            tracingService.Trace($"MapPhone [{phoneType}]: DeliveryStatus='{rawDeliveryStatus}', TargetField='{deliveryStatusFieldName}'");
            if (!string.IsNullOrWhiteSpace(deliveryStatusFieldName) && !string.IsNullOrWhiteSpace(rawDeliveryStatus))
            {
                contact[deliveryStatusFieldName] = rawDeliveryStatus;
                tracingService.Trace($"MapPhone [{phoneType}]: Set {deliveryStatusFieldName} = '{rawDeliveryStatus}'");
            }

            tracingService.Trace($"MapPhone [{phoneType}]: Mapped to {fieldName}");
        }

        public static void MapEmail(VAProfileResponse profile, Entity contact, ITracingService tracingService)
        {
            // Always clear the email group first to remove stale data
            contact["emailaddress1"] = null;
            contact["vhacrm_emailaddress1lastupdated"] = null;
            contact["vhacrm_emailaddress1deliverystatus"] = null;
            tracingService.Trace("MapEmail: Cleared group fields");

            var emails = profile?.ContactInformation?.Emails;
            if (emails == null || emails.Length == 0)
            {
                tracingService.Trace("MapEmail: No emails found, stale data cleared");
                return;
            }

            tracingService.Trace($"MapEmail: Found {emails.Length} email(s), mapping first");

            // Map values from first email
            var email = emails[0];
            if (!string.IsNullOrEmpty(email.EmailAddressText))
                contact["emailaddress1"] = email.EmailAddressText;

            if (email.UpdateDate.HasValue)
            {
                contact["vhacrm_emailaddress1lastupdated"] = email.UpdateDate.Value;
                tracingService.Trace("MapEmail: Set vhacrm_emailaddress1lastupdated");
            }

            var rawDeliveryStatus = email.EmailDeliveryBio?.DeliveryStatus;
            if (!string.IsNullOrWhiteSpace(rawDeliveryStatus))
            {
                contact["vhacrm_emailaddress1deliverystatus"] = rawDeliveryStatus;
                tracingService.Trace("MapEmail: Set vhacrm_emailaddress1deliverystatus");
            }

            tracingService.Trace("MapEmail: Mapping complete");
        }

        // ?? Helpers ??????????????????????????????????????????????????????

        private static void ClearGroup(Entity contact, string[] fields)
        {
            foreach (var field in fields)
                contact[field] = null;
        }

        private static VAProfileAddress FindAddressByPOU(VAProfileResponse profile, string pou)
        {
            var addresses = profile?.ContactInformation?.Addresses;
            if (addresses == null) return null;
            foreach (var addr in addresses)
            {
                if (string.Equals(addr.AddressPOU, pou, StringComparison.OrdinalIgnoreCase))
                    return addr;
            }
            return null;
        }

        private static VAProfilePhone FindPhoneByType(VAProfileResponse profile, string phoneType)
        {
            var phones = profile?.ContactInformation?.Telephones;
            if (phones == null) return null;
            foreach (var phone in phones)
            {
                if (string.Equals(phone.PhoneType, phoneType, StringComparison.OrdinalIgnoreCase))
                    return phone;
            }
            return null;
        }

        // ?? Lookup helpers ???????????????????????????????????????????????

        /// <summary>
        /// Resolves a reference record ID using a cache. On cache miss, queries the primary
        /// entity name first; if that fails (e.g. metadata mismatch), falls back to
        /// <paramref name="fallbackEntity"/>.
        /// </summary>
        private static Guid ResolveCachedLookup(
            Dictionary<string, Guid> cache,
            string lookupKey,
            IOrganizationService service,
            ITracingService tracingService,
            string primaryEntity,
            string primaryIdColumn,
            string fallbackEntity,
            string fallbackIdColumn)
        {
            if (cache.TryGetValue(lookupKey, out var cached))
                return cached;

            var id = LookupReference(service, lookupKey, primaryEntity, primaryIdColumn, fallbackEntity, fallbackIdColumn, tracingService);
            cache[lookupKey] = id ?? Guid.Empty;
            return id ?? Guid.Empty;
        }

        /// <summary>
        /// Looks up a vhacrm_country record by FIPS code (vhacrm_countrycodeiso2).
        /// Uses a prefixed cache key to avoid colliding with name-based entries in the same cache.
        /// </summary>
        private static Guid ResolveCachedLookupByCountryCode(
            Dictionary<string, Guid> cache,
            string codeValue,
            string crmFieldName,
            IOrganizationService service,
            ITracingService tracingService)
        {
            var cacheKey = $"__{crmFieldName}__{codeValue}";
            if (cache.TryGetValue(cacheKey, out var cached))
                return cached;

            Guid result = Guid.Empty;
            try
            {
                var query = new QueryExpression("vhacrm_country")
                {
                    ColumnSet = new ColumnSet("vhacrm_countryid"),
                    Criteria = new FilterExpression(),
                    TopCount = 1
                };
                query.Criteria.AddCondition(crmFieldName, ConditionOperator.Equal, codeValue);

                var results = service.RetrieveMultiple(query);
                tracingService.Trace($"LookupReference: Queried 'vhacrm_country' by '{crmFieldName}' for '{codeValue}', found {results.Entities.Count} matches");

                if (results.Entities.Count > 0)
                    result = results.Entities[0].Id;
            }
            catch (Exception ex)
            {
                tracingService.Trace($"LookupReference: Country code lookup failed for '{codeValue}' on '{crmFieldName}': {ex.GetType().Name}: {ex.Message}");
            }

            cache[cacheKey] = result;
            return result;
        }

        /// <summary>
        /// Looks up a vhacrm_state record by abbreviation (vhacrm_abbreviation_text), e.g. "TX", "VA".
        /// Uses a prefixed cache key to avoid colliding with name-based entries in the same cache.
        /// </summary>
        private static Guid ResolveCachedLookupByAbbreviation(
            Dictionary<string, Guid> cache,
            string code,
            IOrganizationService service,
            ITracingService tracingService,
            string entityName = "vhacrm_state",
            string idColumn = "vhacrm_stateid")
        {
            // Prefix so "TX" (abbreviation key) never collides with a record whose vhacrm_name is "TX"
            var cacheKey = $"__abbr__{code}";
            if (cache.TryGetValue(cacheKey, out var cached))
                return cached;

            Guid result = Guid.Empty;
            try
            {
                var query = new QueryExpression(entityName)
                {
                    ColumnSet = new ColumnSet(idColumn),
                    Criteria = new FilterExpression(),
                    TopCount = 1
                };
                query.Criteria.AddCondition("vhacrm_abbreviation_text", ConditionOperator.Equal, code);

                var results = service.RetrieveMultiple(query);
                tracingService.Trace($"LookupReference: Queried '{entityName}' by abbreviation for '{code}', found {results.Entities.Count} matches");

                if (results.Entities.Count > 0)
                    result = results.Entities[0].Id;
            }
            catch (Exception ex)
            {
                tracingService.Trace($"LookupReference: Abbreviation lookup failed for '{code}': {ex.GetType().Name}: {ex.Message}");
            }

            cache[cacheKey] = result;
            return result;
        }

        /// <summary>
        /// Unified reference lookup with entity-name fallback.
        /// Only falls back on exceptions (metadata entity-not-found), not on zero results.
        /// </summary>
        private static Guid? LookupReference(
            IOrganizationService service,
            string name,
            string primaryEntity,
            string primaryIdColumn,
            string fallbackEntity,
            string fallbackIdColumn,
            ITracingService tracingService)
        {
            try
            {
                return TryLookup(service, name, primaryEntity, primaryIdColumn, tracingService);
            }
            catch (Exception ex)
            {
                tracingService.Trace($"LookupReference: Failed with '{primaryEntity}' for '{name}': {ex.GetType().Name}: {ex.Message}");

                try
                {
                    return TryLookup(service, name, fallbackEntity, fallbackIdColumn, tracingService);
                }
                catch (Exception ex2)
                {
                    tracingService.Trace($"LookupReference: Also failed with '{fallbackEntity}' for '{name}': {ex2.GetType().Name}: {ex2.Message}");
                    return null;
                }
            }
        }

        private static Guid? TryLookup(IOrganizationService service, string name, string entityName, string idColumn, ITracingService tracingService)
        {
            var query = new QueryExpression(entityName)
            {
                ColumnSet = new ColumnSet(idColumn),
                Criteria = new FilterExpression(),
                TopCount = 1
            };
            query.Criteria.AddCondition("vhacrm_name", ConditionOperator.Equal, name);

            var results = service.RetrieveMultiple(query);
            tracingService.Trace($"LookupReference: Queried '{entityName}' for '{name}', found {results.Entities.Count} matches");

            return results.Entities.Count > 0 ? results.Entities[0].Id : (Guid?)null;
        }
    }
}
