using System.ComponentModel.DataAnnotations;
using CheckYourEligibility.API.Boundary.Responses;
using CheckYourEligibility.API.Domain.Constants.ErrorMessages;
using CheckYourEligibility.API.Domain.Validation;
using CheckYourEligibility.API.Gateways.Interfaces;

namespace CheckYourEligibility.API.UseCases;

public interface ISearchFosterFamiliesUseCase
{
    Task<FosterFamiliesSearchResponse> Execute(FosterFamiliesSearchRequest request, int localAuthorityId);
}

public class SearchFosterFamiliesUseCase : ISearchFosterFamiliesUseCase
{
    private readonly IFosterFamilies _gateway;

    public SearchFosterFamiliesUseCase(IFosterFamilies gateway)
    {
        _gateway = gateway;
    }

    public async Task<FosterFamiliesSearchResponse> Execute(FosterFamiliesSearchRequest request, int localAuthorityId)
    {
        ArgumentNullException.ThrowIfNull(request);

        if(request.PageNumber <= 0)
        {
            throw new ValidationException(FosterFamilyValidationMessages.InvalidPageNumber);
        }

        if (request.PageSize <= 0 || request.PageSize > 10)
        {
            throw new ValidationException(FosterFamilyValidationMessages.InvalidPageSize);
        }

        if (!string.IsNullOrEmpty(request.NINOFilter))
        {
            // If NINO filter is supplied then validate the provide NINO before using it to search
            if (!DataValidation.BeAValidNi(request.NINOFilter))
            {
                throw new ValidationException(FosterFamilyValidationMessages.InvalidNINO);
            }
        } 

        request.Status = request.Status?.Trim();

        var response = await _gateway.SearchFosterFamilies(localAuthorityId, request);
        return response ?? new FosterFamiliesSearchResponse { Data = Enumerable.Empty<FosterFamiliesSearchItemResponse>() };
    }
}
