using CheckYourEligibility.API.Domain;

namespace CheckYourEligibility.API.Helpers;

internal static class WorkingFamiliesEventSelection
{
    public static IOrderedQueryable<WorkingFamiliesEvent> OrderByLatest(
        this IQueryable<WorkingFamiliesEvent> events) => events
        .OrderByDescending(item => item.SubmissionDate)
        .ThenByDescending(item => item.CreatedDateTime);

    public static bool HasAmbiguousLatestEvent(IReadOnlyList<WorkingFamiliesEvent> orderedEvents) =>
        orderedEvents.Count > 1 &&
        orderedEvents[0].SubmissionDate == orderedEvents[1].SubmissionDate &&
        orderedEvents[0].CreatedDateTime == orderedEvents[1].CreatedDateTime;
}
