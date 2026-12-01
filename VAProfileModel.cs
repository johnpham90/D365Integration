using System;
using System.Text.Json.Serialization;

namespace VA.MemberServices.ExternalServices.Plugin.Services.VAProfile
{
    // Envelope matching GetVAProfileDataPlugin response wrapper
    internal class VAProfileEnvelope
    {
        public bool ErrorOccurred { get; set; }
        public VAProfileEnvelopeData Data { get; set; }
        public VAProfileEnvelope Body { get; set; }

        // EIS wraps backend failures in an HTTP 200 envelope. "status" is what EIS returned to us;
        // "backendStatus" is what VA Profile actually returned. A backendStatus of 429 is therefore
        // a throttle that never surfaces as a real HTTP 429 on the wire.
        public int? Status { get; set; }
        public int? BackendStatus { get; set; }
    }

    internal class VAProfileEnvelopeData
    {
        public VAProfileMessage[] Messages { get; set; }
        public VAProfileResponse Profile { get; set; }
    }

    internal class VAProfileMessage
    {
        // Stable machine-readable identifiers; prefer these over Text, which is prose.
        public string Code { get; set; }
        public string Key { get; set; }
        public string Severity { get; set; }
        public string Text { get; set; }
    }

    // DTOs aligned to the VA Profile JSON used by mapping code
    public class VAProfileResponse
    {
        public VAProfileContactInfo ContactInformation { get; set; }
    }

    public class VAProfileContactInfo
    {
        public VAProfileAddress[] Addresses { get; set; }
        public VAProfilePhone[] Telephones { get; set; }
        public VAProfileEmail[] Emails { get; set; }
    }

    public class VAProfileAddress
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
        public VAProfileState State { get; set; }
        public VAProfileCountry Country { get; set; }
        public VAProfileProvince Province { get; set; }
        public DateTime? UpdateDate { get; set; }
        public DateTime? EffectiveStartDate { get; set; }

        [JsonPropertyName("overrideIndicator")]
        public bool? AddressOverride { get; set; }
        public bool? BadAddress { get; set; }
    }

    public class VAProfileState
    {
        public string StateCode { get; set; }
        public string StateName { get; set; }
    }

    public class VAProfileProvince
    {
        public string ProvinceCode { get; set; }
        public string ProvinceName { get; set; }
    }

    public class VAProfileCountry
    {
        public string CountryName { get; set; }
        public string CountryCodeFIPS { get; set; }
        public string CountryCodeISO2 { get; set; }
        public string CountryCodeISO3 { get; set; }
    }

    public class VAProfilePhone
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
        public VAProfilePhoneDeliveryBio PhoneDeliveryBio { get; set; }
    }

    public class VAProfilePhoneDeliveryBio
    {
        public string SourceSystem { get; set; }
        public DateTime? SourceDate { get; set; }
        public DateTime? DeliveryStatusDate { get; set; }
        public string DeliveryStatus { get; set; }
    }

    public class VAProfileEmail
    {
        public string EmailAddressText { get; set; }

        public DateTime? UpdateDate { get; set; }
        public DateTime? EffectiveStartDate { get; set; }

        public VAProfileEmailDeliveryBio EmailDeliveryBio { get; set; }
    }

    public class VAProfileEmailDeliveryBio
    {
        public string SourceSystem { get; set; }
        public DateTime? SourceDate { get; set; }
        public DateTime? DeliveryStatusDate { get; set; }
        public string DeliveryStatus { get; set; }
    }
}
