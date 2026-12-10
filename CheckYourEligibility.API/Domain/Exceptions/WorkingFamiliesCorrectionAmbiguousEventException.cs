namespace CheckYourEligibility.API.Domain.Exceptions;

public sealed class WorkingFamiliesCorrectionAmbiguousEventException : WorkingFamiliesCorrectionDataException
{
    public WorkingFamiliesCorrectionAmbiguousEventException()
        : base("Multiple events share the latest submission date and creation timestamp.")
    {
    }
}
