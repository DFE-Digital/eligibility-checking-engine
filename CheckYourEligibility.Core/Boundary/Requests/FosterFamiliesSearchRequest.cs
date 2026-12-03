namespace CheckYourEligibility.Core.Boundary.Requests;

public class FosterFamiliesSearchRequest
{
    public int PageNumber { get; set; }

    public int PageSize { get; set; }

    public string NINOFilter { get; set; }
    public string? Status { get; set; }
}
