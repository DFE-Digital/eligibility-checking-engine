using CheckYourEligibility.Core.Boundary.Responses;
using CheckYourEligibility.Core.Domain.Constants.ErrorMessages;
using CheckYourEligibility.Core.Gateways.Interfaces;
using FluentValidation;

namespace CheckYourEligibility.Core.UseCases;

public interface IUpdateStatusFosterChildUseCase
{
    Task<FosterChildResponse> Execute(Guid fosterChildId, int localAuthorityId, string status);
}

public class UpdateStatusFosterChildUseCase : IUpdateStatusFosterChildUseCase
{
    private readonly IFosterFamilies _gateway;

    public UpdateStatusFosterChildUseCase(IFosterFamilies gateway)
    {
        _gateway = gateway;
    }

    public async Task<FosterChildResponse> Execute(Guid fosterChildId, int localAuthorityId, string status)
    {
        if (fosterChildId == Guid.Empty) throw new ValidationException(FosterFamilyValidationMessages.FosterChildId);

        var fosterChild = await _gateway.GetFosterChild(fosterChildId, localAuthorityId);
        if (fosterChild.Status == status)
        {
            throw new ValidationException($"Foster child is already {status}");
        }

        return await _gateway.UpdateStatusFosterChild(fosterChildId, localAuthorityId, status);
    }
}
