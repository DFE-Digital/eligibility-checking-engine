using CheckYourEligibility.Core.Boundary.Responses;
using CheckYourEligibility.Core.Domain.Constants;
using CheckYourEligibility.Core.Gateways.Interfaces;
using CheckYourEligibility.Core.UseCases;
using FluentAssertions;
using FluentValidation;
using Moq;

namespace CheckYourEligibility.Core.Tests.UseCases;

[TestFixture]
public class UpdateStatusFosterChildUseCaseTests
{
    private Mock<IFosterFamilies> _mockGateway = null!;
    private UpdateStatusFosterChildUseCase _sut = null!;

    [SetUp]
    public void Setup()
    {
        _mockGateway = new Mock<IFosterFamilies>(MockBehavior.Strict);
        _sut = new UpdateStatusFosterChildUseCase(_mockGateway.Object);
    }

    [Test]
    public async Task Execute_Should_Reject_Archiving_An_Archived_Child()
    {
        var fosterChildId = Guid.NewGuid();
        _mockGateway
            .Setup(x => x.GetFosterChild(fosterChildId, 201, false))
            .ReturnsAsync(new FosterChildResponse { Status = FosterFamily.Status.Archived });

        var act = () => _sut.Execute(fosterChildId, 201, FosterFamily.Status.Archived);

        await act.Should().ThrowAsync<ValidationException>();
        _mockGateway.Verify(
            x => x.UpdateStatusFosterChild(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<string>()),
            Times.Never);
    }

    [Test]
    public async Task Execute_Should_Reject_Restoring_An_Active_Child()
    {
        var fosterChildId = Guid.NewGuid();
        _mockGateway
            .Setup(x => x.GetFosterChild(fosterChildId, 201, false))
            .ReturnsAsync(new FosterChildResponse { Status = FosterFamily.Status.Active });

        var act = () => _sut.Execute(fosterChildId, 201, FosterFamily.Status.Active);

        await act.Should().ThrowAsync<ValidationException>();
        _mockGateway.Verify(
            x => x.UpdateStatusFosterChild(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<string>()),
            Times.Never);
    }

    [Test]
    public async Task Execute_Should_Update_When_Child_Is_Not_Already_In_Requested_Status()
    {
        var fosterChildId = Guid.NewGuid();
        var expected = new FosterChildResponse { FosterChildId = fosterChildId, Status = FosterFamily.Status.Archived };
        _mockGateway
            .Setup(x => x.GetFosterChild(fosterChildId, 201, false))
            .ReturnsAsync(new FosterChildResponse { Status = FosterFamily.Status.Active });
        _mockGateway
            .Setup(x => x.UpdateStatusFosterChild(fosterChildId, 201, FosterFamily.Status.Archived))
            .ReturnsAsync(expected);

        var result = await _sut.Execute(fosterChildId, 201, FosterFamily.Status.Archived);

        result.Should().BeSameAs(expected);
    }
}
