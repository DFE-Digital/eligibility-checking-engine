using Newtonsoft.Json;

namespace CheckYourEligibility.API.Boundary.Responses;

public class CheckEligibilityItemBase
{
    public string? EligibilityCheckID { get; set; }
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public string? ErrorCode { get; set; }
    public string NationalInsuranceNumber { get; set; }
    public string Status { get; set; }
    public string? ClientIdentifier { get; set; }

    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public string LastName { get; set; }
    public DateTime Created { get; set; }
    public int? Order { get; set; }
    public string? Reference { get; set; }
}

[JsonObject(ItemNullValueHandling = NullValueHandling.Ignore)]
public class CheckEligibilityItem : CheckEligibilityItemBase
{
    public string? FirstName { get; set; }
    public string? ChildFirstName { get; set; }
    public string? ChildLastName { get; set; }
    public string? ChildDateOfBirth { get; set; }
    public string? ChildSchoolURN { get; set; }
    public string? EmailAddress { get; set; }
    public string DateOfBirth { get; set; }
    public string? Tier { get; set; }
    public string? EligibilityEndDate { get; set; }
    public string? NationalAsylumSeekerServiceNumber { get; set; }

  
}

public class CheckEligibilityItemResponse<T> where T : CheckEligibilityItemBase
{
    public T Data { get; set; }
    public CheckEligibilityResponseLinks Links { get; set; }
}