using System;
using System.Text.Json.Serialization;

namespace Contoso.MemberServices.ExternalServices.Plugin.Services.ExternalProfile
{
    // Envelope matching GetExternalProfileDataPlugin response wrapper
    internal class ExternalProfileEnvelope
    {
        public bool ErrorOccurred { get; set; }
        public ExternalProfileEnvelopeData Data { get; set; }
        public ExternalProfileEnvelope Body { get; set; }

        // The gateway wraps backend failures in an HTTP 200 envelope. "status" is what the gateway returned to us;
        // "backendStatus" is what the profile service actually returned. A backendStatus of 429 is therefore
        // a throttle that never surfaces as a real HTTP 429 on the wire.
        public int? Status { get; set; }
        public int? BackendStatus { get; set; }
    }

    internal class ExternalProfileEnvelopeData
    {
        public ExternalProfileMessage[] Messages { get; set; }
        public ExternalProfileResponse Profile { get; set; }
    }

    internal class ExternalProfileMessage
    {
        // Stable machine-readable identifiers; prefer these over Text, which is prose.
        public string Code { get; set; }
        public string Key { get; set; }
        public string Severity { get; set; }
        public string Text { get; set; }
    }

    // DTOs aligned to the external profile JSON used by mapping code
    public class ExternalProfileResponse
    {
        public ExternalProfileContactInfo ContactInformation { get; set; }
    }

    public class ExternalProfileContactInfo
    {
        public ExternalProfileAddress[] Addresses { get; set; }
        public ExternalProfilePhone[] Telephones { get; set; }
        public ExternalProfileEmail[] Emails { get; set; }
    }

    public class ExternalProfileAddress
    {
        public string AddressPOU { get; set; }
        public string AddressType { get; set; }
        public string AddressLine1 { get; set; }
        public string AddressLine2 { get; set; }
        public string AddressLine3 { get; set; }
        public string CityName { get; set; }
        public string ZipCode5 { get; set; }
        public string ZipCode4 { get; set; }
        public string IntPostalCode { get; set; }
        public ExternalProfileState State { get; set; }
        public ExternalProfileCountry Country { get; set; }
        public ExternalProfileProvince Province { get; set; }
        public DateTime? UpdateDate { get; set; }
        public DateTime? EffectiveStartDate { get; set; }

        [JsonPropertyName("overrideIndicator")]
        public bool? AddressOverride { get; set; }
        public bool? BadAddress { get; set; }
    }

    public class ExternalProfileState
    {
        public string StateCode { get; set; }
        public string StateName { get; set; }
    }

    public class ExternalProfileProvince
    {
        public string ProvinceCode { get; set; }
        public string ProvinceName { get; set; }
    }

    public class ExternalProfileCountry
    {
        public string CountryName { get; set; }
        public string CountryCodeFIPS { get; set; }
        public string CountryCodeISO2 { get; set; }
        public string CountryCodeISO3 { get; set; }
    }

    public class ExternalProfilePhone
    {
        public string PhoneType { get; set; }
        public string CountryCode { get; set; }
        public string AreaCode { get; set; }
        public string PhoneNumber { get; set; }
        [JsonPropertyName("phoneNumberExt")]
        public string Extension { get; set; }
        public bool? InternationalIndicator { get; set; }

        public DateTime? UpdateDate { get; set; }
        public DateTime? EffectiveStartDate { get; set; }

        [JsonPropertyName("textMessageDeliveryBio")]
        public ExternalProfilePhoneDeliveryBio PhoneDeliveryBio { get; set; }
    }

    public class ExternalProfilePhoneDeliveryBio
    {
        public string SourceSystem { get; set; }
        public DateTime? SourceDate { get; set; }
        public DateTime? DeliveryStatusDate { get; set; }
        public string DeliveryStatus { get; set; }
    }

    public class ExternalProfileEmail
    {
        public string EmailAddressText { get; set; }

        public DateTime? UpdateDate { get; set; }
        public DateTime? EffectiveStartDate { get; set; }

        public ExternalProfileEmailDeliveryBio EmailDeliveryBio { get; set; }
    }

    public class ExternalProfileEmailDeliveryBio
    {
        public string SourceSystem { get; set; }
        public DateTime? SourceDate { get; set; }
        public DateTime? DeliveryStatusDate { get; set; }
        public string DeliveryStatus { get; set; }
    }
}
