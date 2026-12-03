using CheckYourEligibility.Core.Boundary.Requests;
using CheckYourEligibility.Core.Boundary.Responses;
using CheckYourEligibility.Core.Domain;

namespace CheckYourEligibility.Core.Gateways.Interfaces
{
    public interface IFosterFamilies
    {
        //FosterCarer

        Task<FosterFamilyResponse> GetFosterFamily(Guid fosterCarerId, int localAuthorityId, bool includeChildren = false);

        Task<FosterFamilyCreatedResponse> CreateFosterFamily(FosterFamilyRequest request);

        Task<FosterCarer> GetFosterCarer(Guid fosterCarerId, int localAuthorityId);

        Task UpdateFosterCarer(Guid fosterCarerId, int localAuthorityId, UpdateFosterCarerRequest request);

        Task DeleteFosterCarer(Guid fosterCarerId, int localAuthorityId);

        Task DeleteFosterPartner(Guid fosterCarerId, int localAuthorityId);

        Task<FosterFamiliesSearchResponse> SearchFosterFamilies(int localAuthorityId, FosterFamiliesSearchRequest request);

        // FosterChild

        Task<FosterChildResponse> GetFosterChild(Guid fosterChildId, int localAuthorityId, bool includeFosterCarer = false);

        Task<FosterChildResponse> CreateFosterChild(FosterChildRequest request, int localAutorityId, Guid fosterCarerId, DateTime submissionDate);

        Task<FosterChildResponse> UpdateFosterChild(Guid fosterChildId, int localAuthorityId, UpdateFosterChildRequest request);

        Task<FosterChildResponse> ReconfirmFosterChild(Guid fosterChildId, int localAuthorityId, DateTime submissionDate);

        Task<FosterCodePreviewResponse> PreviewReconfirmFosterChild(Guid fosterChildId, int localAuthorityId, DateTime submissionDate);

        Task<FosterChildResponse> UpdateStatusFosterChild(Guid fosterChildId, int localAuthorityId, string status);

        Task DeleteFosterChild(Guid fosterChildId, int localAuthorityId);
    }
}
