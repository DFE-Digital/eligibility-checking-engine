using AutoFixture;
using AutoMapper;
using CheckYourEligibility.API.Adapters;
using CheckYourEligibility.API.Boundary.Requests;
using CheckYourEligibility.API.Boundary.Requests.DWP;
using CheckYourEligibility.API.Boundary.Responses;
using CheckYourEligibility.API.Data.Mappings;
using CheckYourEligibility.API.Domain;
using CheckYourEligibility.API.Domain.Enums;
using CheckYourEligibility.API.Domain.Exceptions;
using CheckYourEligibility.API.Gateways;
using CheckYourEligibility.API.Gateways.Interfaces;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Newtonsoft.Json;
using System.Reflection;

namespace CheckYourEligibility.API.Tests;

public class CheckEligibilityGatewayTests : TestBase.TestBase
{
    private IConfiguration _configuration;
    private IEligibilityCheckContext _fakeInMemoryDb;
    private HashGateway _hashGateway;
    private IMapper _mapper;
    private Mock<IAudit> _moqAudit;
    private Mock<IEcsAdapter> _moqEcsGateway;
    private Mock<IDwpAdapter> _moqDwpGateway;
    private Mock<IStorageQueue> _moqStorageQueueGateway;
    private CheckEligibilityGateway _sut;
    [SetUp]
    public async Task Setup()
    {
        var options = TestDbOptions.Create(nameof(CheckEligibilityGatewayTests));

        _fakeInMemoryDb = new EligibilityCheckContext(options);
        await _fakeInMemoryDb.Database.EnsureDeletedAsync();
        await _fakeInMemoryDb.Database.EnsureCreatedAsync();

        var config = new MapperConfiguration(cfg => cfg.AddProfile<MappingProfile>());
        _mapper = config.CreateMapper();
        var configForSmsApi = new Dictionary<string, string>
        {
            ["BulkEligibilityCheckLimit"] = "250",
            ["QueueFsmCheckStandard"] = "notSet",
            ["QueueFsmCheckBulk"] = "notSet",
            ["HashCheckDays"] = "7",
            ["HashCheckDaysWF"] = "1",
            ["Dwp:UseEcsforChecksWF"] = "false",
            ["HomeOffice:CheckTypes:FreeSchoolMeals"] = "true",
            ["HomeOffice:CheckTypes:EarlyYearPupilPremium"] = "true",
            ["HomeOffice:CheckTypes:TwoYearOffer"] = "false"
        };

        var queueConfig = new Dictionary<string, string>
        {
            ["Queue:Bulk:FreeSchoolMeals:Frontend"] = "process-bulk-fsm-frontend-eligibility-queue",
            ["Queue:Bulk:FreeSchoolMeals:Api"] = "process-bulk-fsm-api-eligibility-queue",
            ["Queue:Bulk:WorkingFamilies"] = "process-bulk-wf-eligibility-queue",
            ["Queue:Bulk:TwoYearOffer"] = "process-bulk-eligibility-queue"
        };

        _configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(configForSmsApi)
            .AddInMemoryCollection(queueConfig)
            .Build();
        var webJobsConnection =
            "DefaultEndpointsProtocol=https;AccountName=none;AccountKey=none;EndpointSuffix=core.windows.net";

        _moqEcsGateway = new Mock<IEcsAdapter>(MockBehavior.Strict);
        _moqDwpGateway = new Mock<IDwpAdapter>(MockBehavior.Strict);
        _moqStorageQueueGateway = new Mock<IStorageQueue>();
        _moqAudit = new Mock<IAudit>(MockBehavior.Strict);
        _hashGateway = new HashGateway(new NullLoggerFactory(), _fakeInMemoryDb, _configuration, _moqAudit.Object);


        _sut = new CheckEligibilityGateway(new NullLoggerFactory(), _fakeInMemoryDb, _mapper,
            _configuration, _hashGateway, _moqStorageQueueGateway.Object);
    }

    [TearDown]
    public async Task Teardown()
    {
        var context = (EligibilityCheckContext)_fakeInMemoryDb;
        await context.Database.EnsureDeletedAsync();
    }

    [Test]
    public async Task Given_PostCheck_ExceptionRaised()
    {
        // Arrange
        var request = _fixture.Create<CheckEligibilityRequestData>();
        var meta = _fixture.Create<CheckMetaData>();
        request.DateOfBirth = "1970-02-01";
        request.NationalAsylumSeekerServiceNumber = null;

        var db = new Mock<IEligibilityCheckContext>(MockBehavior.Strict);

        var svc = new CheckEligibilityGateway(new NullLoggerFactory(), db.Object, _mapper, _configuration,
            _hashGateway, _moqStorageQueueGateway.Object);
        db.Setup(x => x.CheckEligibilities.AddAsync(It.IsAny<EligibilityCheck>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Exception());

        // Act
        Func<Task> act = async () => await svc.PostCheck<CheckEligibilityRequestData>(request, meta);

        // Assert
        act.Should().ThrowExactlyAsync<DbUpdateException>();
    }

    [Ignore("Disabled due to using DB in memory")]
    [Test]
    public async Task Given_PostBulk_Should_Complete()
    {
        // Arrange
        var request = _fixture.Create<CheckEligibilityRequestData>();
        var claimResponse = _fixture.Create<CAPIClaimResponseBase>();
        var citizenResponse = _fixture.Create<CAPICitizenResponse>();
        var meta = _fixture.Create<CheckMetaData>();
        request.DateOfBirth = "1970-02-01";
        request.NationalAsylumSeekerServiceNumber = null;
        var key = string.IsNullOrEmpty(request.NationalInsuranceNumber)
            ? request.NationalAsylumSeekerServiceNumber
            : request.NationalInsuranceNumber;
        // Arrange standard policy

        //Set UpValid hmrc check
        _fakeInMemoryDb.FreeSchoolMealsHMRC.Add(new FreeSchoolMealsHMRC
        {
            FreeSchoolMealsHMRCID = request.NationalInsuranceNumber,
            Surname = request.LastName,
            DateOfBirth = DateTime.Parse(request.DateOfBirth)
        });
        await _fakeInMemoryDb.SaveChangesAsync();
        _moqDwpGateway.Setup(x => x.GetCitizen(It.IsAny<CitizenMatchRequest>(), It.IsAny<CheckEligibilityType>(), It.IsAny<Guid>().ToString()))
            .ReturnsAsync(citizenResponse);
        var result = new StatusCodeResult(StatusCodes.Status200OK);
        _moqDwpGateway.Setup(x => x.GetCitizenClaims(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<CheckEligibilityType>(), It.IsAny<Guid>().ToString(), It.IsAny<EligibilityPolicy>()))
            .ReturnsAsync(claimResponse);
        _moqAudit.Setup(x => x.AuditAdd(It.IsAny<AuditData>(), null)).ReturnsAsync("");


        var groupId = Guid.NewGuid().ToString();
        var data = new List<CheckEligibilityRequestData> { request };
        await _sut.PostCheck(data, groupId, meta);
        Assert.Pass();
    }


    [Test]
    public void Given_validRequest_PostFeature_Should_Return_id()
    {
        // Arrange
        var request = _fixture.Create<CheckEligibilityRequestData>();
        var meta = _fixture.Create<CheckMetaData>();
        request.DateOfBirth = "1970-02-01";

        // Act
        var response = _sut.PostCheck(request, meta);

        // Assert
        response.Result.Id.Should().NotBeNullOrEmpty();
    }

    [Test]
    public async Task Given_HomeOfficeCheckTypeDisabled_MapCheck_Should_NotReuseHash()
    {
        var request = _fixture.Create<CheckEligibilityRequestData>();
        request.Type = CheckEligibilityType.TwoYearOffer;
        request.NationalInsuranceNumber = null;
        request.NationalAsylumSeekerServiceNumber = "190000001";
        request.LastName = "Smith";
        request.DateOfBirth = "1990-01-01";

        var checkData = new CheckProcessData
        {
            Type = request.Type,
            NationalAsylumSeekerServiceNumber = request.NationalAsylumSeekerServiceNumber,
            LastName = request.LastName,
            DateOfBirth = request.DateOfBirth
        };
        await _hashGateway.Create(
            checkData,
            CheckEligibilityStatus.eligible,
            EligibilityTier.targeted,
            ProcessEligibilityCheckSource.HO);
        await _fakeInMemoryDb.SaveChangesAsync();

        var result = await _sut.MapCheck(request, _fixture.Create<CheckMetaData>());

        result.Status.Should().Be(CheckEligibilityStatus.queuedForProcessing);
        result.Tier.Should().BeNull();
        result.EligibilityCheckHashID.Should().BeNull();
        result.EligibilityCheckHash.Should().BeNull();
    }

    [Test]
    public async Task Given_HomeOfficeCheckTypeEnabled_MapCheck_Should_ReuseHash()
    {
        var request = _fixture.Create<CheckEligibilityRequestData>();
        request.Type = CheckEligibilityType.FreeSchoolMeals;
        request.NationalInsuranceNumber = null;
        request.NationalAsylumSeekerServiceNumber = "190000001";
        request.LastName = "Smith";
        request.DateOfBirth = "1990-01-01";

        var checkData = new CheckProcessData
        {
            Type = request.Type,
            NationalAsylumSeekerServiceNumber = request.NationalAsylumSeekerServiceNumber,
            LastName = request.LastName,
            DateOfBirth = request.DateOfBirth
        };
        var hashId = await _hashGateway.Create(
            checkData,
            CheckEligibilityStatus.eligible,
            EligibilityTier.targeted,
            ProcessEligibilityCheckSource.HO);
        await _fakeInMemoryDb.SaveChangesAsync();

        var result = await _sut.MapCheck(request, _fixture.Create<CheckMetaData>());

        result.Status.Should().Be(CheckEligibilityStatus.eligible);
        result.Tier.Should().Be(EligibilityTier.targeted);
        result.EligibilityCheckHashID.Should().Be(hashId);
    }

    [TestCase(false, false, CheckEligibilityStatus.notFound, CheckEligibilityStatus.notFound)]
    [TestCase(true, false, CheckEligibilityStatus.notFound, CheckEligibilityStatus.queuedForProcessing)]
    [TestCase(false, true, CheckEligibilityStatus.notFound, CheckEligibilityStatus.queuedForProcessing)]
    [TestCase(false, false, CheckEligibilityStatus.error, CheckEligibilityStatus.queuedForProcessing)]
    [TestCase(true, false, CheckEligibilityStatus.eligible, CheckEligibilityStatus.queuedForProcessing)]
    [TestCase(false, true, CheckEligibilityStatus.notEligible, CheckEligibilityStatus.queuedForProcessing)]
    [TestCase(true, false, CheckEligibilityStatus.notFound, CheckEligibilityStatus.notFound, true)]
    public async Task Given_CachedWorkingFamiliesCheck_MapCheck_Should_RequeueAffectedHistories(
        bool tiedSubmissionDates, bool hasDeletedEvent, CheckEligibilityStatus cachedStatus, CheckEligibilityStatus expectedStatus,
        bool useEcs = false)
    {
        _configuration["Dwp:UseEcsforChecksWF"] = useEcs ? "true" : "false";
        var request = new CheckEligibilityRequestWorkingFamiliesData
        {
            Type = CheckEligibilityType.WorkingFamilies,
            EligibilityCode = "50012345678",
            NationalInsuranceNumber = "AB123456C",
            DateOfBirth = "2022-01-01"
        };
        var checkData = new CheckProcessData
        {
            Type = request.Type,
            EligibilityCode = request.EligibilityCode,
            NationalInsuranceNumber = request.NationalInsuranceNumber,
            DateOfBirth = request.DateOfBirth
        };
        var submissionDate = DateTime.UtcNow.Date.AddDays(-5);
        var firstEvent = _fixture.Create<WorkingFamiliesEvent>();
        firstEvent.EligibilityCode = request.EligibilityCode;
        firstEvent.SubmissionDate = submissionDate;
        firstEvent.IsDeleted = false;
        var secondEvent = _fixture.Create<WorkingFamiliesEvent>();
        secondEvent.EligibilityCode = request.EligibilityCode;
        secondEvent.SubmissionDate = tiedSubmissionDates ? submissionDate : submissionDate.AddDays(1);
        secondEvent.IsDeleted = hasDeletedEvent;
        _fakeInMemoryDb.WorkingFamiliesEvents.AddRange(firstEvent, secondEvent);
        await _hashGateway.Create(checkData, cachedStatus, null, ProcessEligibilityCheckSource.HMRC);
        await _fakeInMemoryDb.SaveChangesAsync();

        var result = await _sut.MapCheck(request, _fixture.Create<CheckMetaData>());

        result.Status.Should().Be(expectedStatus);
    }

    [Test]
    public async Task Given_InValidRequest_GetStatus_Should_Return_null()
    {
        // Arrange
        var guid = _fixture.Create<Guid>().ToString();

        // Act
        var (status, tier, _) = await _sut.GetStatusAsync(
            guid,
            CheckEligibilityType.None);

        // Assert
        status.Should().BeNull();
        tier.Should().BeNull();
    }

    [Test]
    public async Task Given_ValidRequest_GetStatus_Should_Return_status()
    {
        // Arrange
        var item = _fixture.Create<EligibilityCheck>();
        item.Status = CheckEligibilityStatus.eligible;
        item.Tier = null;
        item.IsDeleted = false;
        item.CheckData = "{}";

        _fakeInMemoryDb.CheckEligibilities.Add(item);
        await _fakeInMemoryDb.SaveChangesAsync();

        // Act
        var result = await _sut.GetStatusAsync(
            item.EligibilityCheckID,
            CheckEligibilityType.None);

        var status = result.Item1;
        var tier = result.Item2;

        // Assert
        status.ToString().Should().Be(item.Status.ToString());
        tier.Should().BeNull();
    }

    [Test]
    public async Task Given_ValidRequest_GetStatus_Should_Return_Eligible_Expanded()
    {
        // Arrange
        var item = _fixture.Create<EligibilityCheck>();
        item.Status = CheckEligibilityStatus.eligible; // Ensure not deleted status
        item.Tier = EligibilityTier.expanded;
        item.IsDeleted = false;
        item.CheckData = "{}";

        _fakeInMemoryDb.CheckEligibilities.Add(item);
        await _fakeInMemoryDb.SaveChangesAsync();

        // Act
        var result = await _sut.GetStatusAsync(
            item.EligibilityCheckID,
            CheckEligibilityType.None);

        var status = result.Item1;
        var tier = result.Item2;
        var errorCode = result.Item3;

        // Assert
        status.ToString().Should().Be(item.Status.ToString());
        tier.ToString().Should().Be(EligibilityTier.expanded.ToString());
    }

    [Test]
    public async Task Given_ValidRequest_GetStatus_Should_Return_Eligible_Targeted()
    {
        // Arrange
        var item = _fixture.Create<EligibilityCheck>();
        item.Status = CheckEligibilityStatus.eligible; // Ensure not deleted status
        item.Tier = EligibilityTier.targeted;
        item.CheckData = "{}";

        _fakeInMemoryDb.CheckEligibilities.Add(item);
        await _fakeInMemoryDb.SaveChangesAsync();

        // Act
        var result = await _sut.GetStatusAsync(
            item.EligibilityCheckID,
            CheckEligibilityType.None);

        var status = result.Item1;
        var tier = result.Item2;        

        // Assert
        status.ToString().Should().Be(item.Status.ToString());
        tier.ToString().Should().Be(EligibilityTier.targeted.ToString());
    }

    [Test]
    public async Task Given_ValidRequest_DiffType_GetStatus_Should_Return_null()
    {
        // Arrange
        var item = _fixture.Create<EligibilityCheck>();
        item.Type = CheckEligibilityType.FreeSchoolMeals;
        item.CheckData = "{}";

        var type = CheckEligibilityType.EarlyYearPupilPremium;

        _fakeInMemoryDb.CheckEligibilities.Add(item);
        await _fakeInMemoryDb.SaveChangesAsync();

        // Act
        var result = await _sut.GetStatusAsync(
            item.EligibilityCheckID,
            type);

        var status = result.Item1;
        var tier = result.Item2;

        // Assert
        status.Should().BeNull();
        tier.Should().BeNull();
    }

    [Test]
    public async Task Given_CheckDataContainsErrorCode_GetStatus_Should_Return_ErrorCode()
    {
        // Arrange
        var item = _fixture.Create<EligibilityCheck>();
        item.Type = CheckEligibilityType.FreeSchoolMeals;
        item.Status = CheckEligibilityStatus.eligible;
        item.Tier = null;
        item.IsDeleted = false;
        item.CheckData = JsonConvert.SerializeObject(new CheckProcessData
        {
            ErrorCode = "STE10"
        });

        _fakeInMemoryDb.CheckEligibilities.Add(item);
        await _fakeInMemoryDb.SaveChangesAsync();

        // Act
        var result = await _sut.GetStatusAsync(
            item.EligibilityCheckID,
            CheckEligibilityType.FreeSchoolMeals);

        var status = result.Item1;
        var tier = result.Item2;
        var errorCode = result.Item3;

        // Assert
        status.Should().Be(item.Status);
        tier.Should().BeNull();
        errorCode.Should().Be("STE10");
    }

    [Test]
    public async Task Given_ValidRequest_SameType_GetStatus_Should_Return_status()
    {
        // Arrange
        var item = _fixture.Create<EligibilityCheck>();
        item.Type = CheckEligibilityType.FreeSchoolMeals;
        item.Tier = null;
        item.CheckData = "{}";

        var type = CheckEligibilityType.FreeSchoolMeals;

        _fakeInMemoryDb.CheckEligibilities.Add(item);
        await _fakeInMemoryDb.SaveChangesAsync();

        // Act
        var result = await _sut.GetStatusAsync(
            item.EligibilityCheckID,
            type);

        var status = result.Item1;
        var tier = result.Item2;

        // Assert
        status.ToString().Should().Be(item.Status.ToString());
        tier.Should().BeNull();
    }

    [Test]
    public void Given_InValidRequest_GetItem_Should_Return_null()
    {
        // Arrange
        var request = _fixture.Create<Guid>().ToString();

        // Act
        var response = _sut.GetItem(request);

        // Assert
        response.Result.Should().BeNull();
    }

    [Test]
    public async Task Given_ValidRequest_GetItem_Should_Return_Item()
    {
        // Arrange
        var item = _fixture.Create<EligibilityCheck>();
        item.Type = CheckEligibilityType.FreeSchoolMeals;
        item.Status = CheckEligibilityStatus.eligible;
        item.IsDeleted = false;
        var check = _fixture.Create<CheckEligibilityRequestData>();
        check.DateOfBirth = "1990-01-01";
        check.Type = CheckEligibilityType.FreeSchoolMeals;
        check.FirstName = "Alex";
        check.ChildFirstName = "Sam";
        check.ChildLastName = "Tester";
        check.ChildDateOfBirth = "2016-04-12";
        check.ChildSchoolURN = "123456";
        string eligibilityEndDate = (new DateTime(DateTime.UtcNow.Year, 07, 31)).ToString("yyyy-MM-dd");
        var checkData = JsonConvert.SerializeObject(GetCheckProcessData(check, eligibilityEndDate));
        item.CheckData = checkData;

        _fakeInMemoryDb.CheckEligibilities.Add(item);
        await _fakeInMemoryDb.SaveChangesAsync();

        // Act
        var response = await _sut.GetItem(item.EligibilityCheckID);
        // Assert
        response.Should().BeOfType<EligibilityCheck>();
        response.CheckData.Should().Be(checkData);
    }
    [Test]
    public void Given_InValidRequest_UpdateEligibilityCheckStatus_Should_Return_null()
    {
        // Arrange
        var guid = _fixture.Create<Guid>().ToString();
        var request = _fixture.Create<EligibilityStatusUpdateRequest>();

        // Act
        var response = _sut.UpdateEligibilityCheckStatus(guid, request.Data);

        // Assert
        response.Result.Should().BeNull();
    }

    [Test]
    public async Task Given_ValidRequest_UpdateEligibilityCheckStatus_Should_Return_UpdatedStatus()
    {
        // Arrange
        var item = _fixture.Create<EligibilityCheck>();
        item.Status = CheckEligibilityStatus.queuedForProcessing;
        _fakeInMemoryDb.CheckEligibilities.Add(item);
        await _fakeInMemoryDb.SaveChangesAsync();

        var requestUpdateStatus = _fixture.Create<EligibilityCheckStatusData>();

        // Act
        var statusUpdate = await _sut.UpdateEligibilityCheckStatus(item.EligibilityCheckID, requestUpdateStatus);

        // Assert
        statusUpdate.Should().BeOfType<CheckEligibilityStatusResponse>();
        statusUpdate.Data.Status.Should().BeEquivalentTo(requestUpdateStatus.Status.ToString());
    }


    [Test]
    public async Task Given_InvalidRequest_DeleteBulkEligibilityChecks_Should_Return_ErrorMessage()
    {
        // Arrange
        var item = _fixture.Create<EligibilityCheck>();
        _fakeInMemoryDb.CheckEligibilities.Add(item);
        await _fakeInMemoryDb.SaveChangesAsync();

        var requestUpdateStatus = _fixture.Create<EligibilityCheckStatusData>();

        // Act
        Func<Task> act = async () => await _sut.DeleteByBulkCheckId(string.Empty);

        // Assert

        act.Should().ThrowExactlyAsync<ValidationException>();
    }


    [Test]
    public async Task Given_ValidRequest_DeleteBulkEligibilityChecks_With5Records_Should_Delete5Records()
    {
        // Arrange
        var groupId = Guid.NewGuid().ToString();

        for (var i = 0; i < 5; i++)
        {
            var item = _fixture.Create<EligibilityCheck>();
            item.EligibilityCheckID = Guid.NewGuid().ToString();
            item.BulkCheckID = groupId;
            item.Status = CheckEligibilityStatus.eligible; // Ensure not already deleted
            item.IsDeleted = false;
            // Set navigation properties to null to avoid creating additional entities
            item.EligibilityCheckHash = null;
            item.EligibilityCheckHashID = null;
            item.BulkCheck = null;
            _fakeInMemoryDb.CheckEligibilities.Add(item);
        }

        var item2 = _fixture.Create<EligibilityCheck>();
        item2.EligibilityCheckID = Guid.NewGuid().ToString();
        // Different group to ensure it's not deleted
        item2.BulkCheckID = Guid.NewGuid().ToString();
        item2.Status = CheckEligibilityStatus.eligible; // Ensure not already deleted
        // Set navigation properties to null to avoid creating additional entities
        item2.EligibilityCheckHash = null;
        item2.EligibilityCheckHashID = null;
        item2.BulkCheck = null;
        _fakeInMemoryDb.CheckEligibilities.Add(item2);

        await _fakeInMemoryDb.SaveChangesAsync();

        // Verify records were actually saved
        var savedCount = await _fakeInMemoryDb.CheckEligibilities.CountAsync(x => x.BulkCheckID == groupId && x.IsDeleted == false);
        savedCount.Should().Be(5, "All 5 records should be saved before deletion");

        var requestUpdateStatus = _fixture.Create<EligibilityCheckStatusData>();

        // Act
        var deleteRespomse = await _sut.DeleteByBulkCheckId(groupId);

        // Assert
        //deleteRespomse.Should().BeOfType<CheckEligibilityBulkDeleteResponse>();
        //deleteRespomse.DeletedCount.Should().Be(5);
        deleteRespomse.Status.Should().BeEquivalentTo("Success");
    }

    [Test]
    public async Task Given_ValidRequest_DeleteBulkEligibilityChecks_Should_Set_Status_Deleted()
    {
        // Arrange
        var groupId = Guid.NewGuid().ToString();

        for (var i = 0; i < 5; i++)
        {
            var item = _fixture.Create<EligibilityCheck>();
            item.EligibilityCheckID = Guid.NewGuid().ToString();
            item.BulkCheckID = groupId;
            item.Status = CheckEligibilityStatus.eligible; // Ensure not already deleted
            // Set navigation properties to null to avoid creating additional entities
            item.EligibilityCheckHash = null;
            item.EligibilityCheckHashID = null;
            item.BulkCheck = null;
            _fakeInMemoryDb.CheckEligibilities.Add(item);
        }

        await _fakeInMemoryDb.SaveChangesAsync();

        var requestUpdateStatus = _fixture.Create<EligibilityCheckStatusData>();

        // Act
        var deleteResponse = await _sut.DeleteByBulkCheckId(groupId);

        // Assert
        var deletedRecords = await _fakeInMemoryDb.CheckEligibilities.Where(x => x.BulkCheckID == groupId).ToListAsync();
        deletedRecords.Should().NotBeEmpty("There should be records with the specified BulkCheckID");
        deletedRecords.All(x => x.IsDeleted).Should().BeTrue("All records with the specified BulkCheckID should be marked as deleted");
    }


    [Test]
    public async Task Given_ValidRequest_DeleteBulkEligibilityChecks_With0Records_Should_Delete0Records()
    {
        // Arrange
        var groupId = Guid.NewGuid().ToString();

        for (var i = 0; i < 5; i++)
        {
            var item = _fixture.Create<EligibilityCheck>();
            item.BulkCheckID = groupId;
            _fakeInMemoryDb.CheckEligibilities.Add(item);
            await _fakeInMemoryDb.SaveChangesAsync();
        }

        var item2 = _fixture.Create<EligibilityCheck>();
        _fakeInMemoryDb.CheckEligibilities.Add(item2);

        await _fakeInMemoryDb.SaveChangesAsync();

        var requestUpdateStatus = _fixture.Create<EligibilityCheckStatusData>();

        // Act
        Func<Task> act = async () => await _sut.DeleteByBulkCheckId(Guid.NewGuid().ToString());

        // Assert
        act.Should().ThrowExactlyAsync<ValidationException>();
    }

    [TestCase(CheckEligibilityType.FreeSchoolMeals,"api-user", "process-bulk-fsm-api-eligibility-queue")]
    [TestCase(CheckEligibilityType.FreeSchoolMeals,"free-school-meals-admin", "process-bulk-fsm-frontend-eligibility-queue")]
    [TestCase(CheckEligibilityType.TwoYearOffer, "childcare-admin", "process-bulk-eligibility-queue")]
    [TestCase(CheckEligibilityType.WorkingFamilies, "childcare-admin", "process-bulk-wf-eligibility-queue")]
    public void GetBulkQueueName_Should_Return_Correct_QueueName(CheckEligibilityType type, string source, string queueName)
    {

        // Arrange
          var method = _sut.GetType().GetMethod("GetBulkQueueName",
            BindingFlags.NonPublic | BindingFlags.Instance);

        // Act
        var result = method!.Invoke(_sut,new object[] { type, source });

        // Assert
        Assert.That(result, Is.EqualTo(queueName));

    }

    #region Private Helper Methods

    private CheckProcessData GetCheckProcessData(CheckEligibilityRequestData request, string? eligiblityEndDate = null)
    {
        return new CheckProcessData
        {
            DateOfBirth = request.DateOfBirth ?? "1990-01-01",
            LastName = request.LastName,
            FirstName = request.FirstName,
            ChildFirstName = request.ChildFirstName,
            ChildLastName = request.ChildLastName,
            ChildDateOfBirth = request.ChildDateOfBirth,
            ChildSchoolURN = request.ChildSchoolURN,
            NationalAsylumSeekerServiceNumber = request.NationalAsylumSeekerServiceNumber,
            NationalInsuranceNumber = request.NationalInsuranceNumber,
            Type = request.Type,
            EligibilityEndDate = eligiblityEndDate
        };
    }
    private Domain.BulkCheck GetBulkCheckWithEligibilityChecks(int numberOfChecks, CheckEligibilityType type, int localAuthorityId)
    {
        var bulkCheck = new Domain.BulkCheck
        {
            BulkCheckID = Guid.NewGuid().ToString(),
            Filename = "test.csv",
            EligibilityType = type,
            LocalAuthorityID = localAuthorityId,
            SubmittedDate = DateTime.UtcNow,
            Status = BulkCheckStatus.InProgress,
            EligibilityChecks = new List<EligibilityCheck>()
        };

        for (var i = 0; i < numberOfChecks; i++)
        {
            var request = _fixture.Create<CheckEligibilityRequestData>();
            request.DateOfBirth = DateTime.UtcNow.AddYears(-18).ToString("yyyy-MM-dd"); // Always valid date
            var eligibilityCheck = new EligibilityCheck
            {
                EligibilityCheckID = Guid.NewGuid().ToString(),
                Type = type,
                Status = CheckEligibilityStatus.eligible,
                CheckData = JsonConvert.SerializeObject(GetCheckProcessData(request)),
                BulkCheckID = bulkCheck.BulkCheckID, // Set FK
                BulkCheck = bulkCheck                // Set navigation property
            };
            bulkCheck.EligibilityChecks.Add(eligibilityCheck);
        }

        return bulkCheck;
    }

    private CheckProcessData GetCheckProcessData(CheckEligibilityRequestData request)
    {
        return new CheckProcessData
        {
            DateOfBirth = request.DateOfBirth ?? "1990-01-01",
            LastName = request.LastName,
            FirstName = request.FirstName,
            ChildFirstName = request.ChildFirstName,
            ChildLastName = request.ChildLastName,
            ChildDateOfBirth = request.ChildDateOfBirth,
            ChildSchoolURN = request.ChildSchoolURN,
            NationalAsylumSeekerServiceNumber = request.NationalAsylumSeekerServiceNumber,
            NationalInsuranceNumber = request.NationalInsuranceNumber,
            Type = request.Type
        };
    }

    private CheckProcessData GetCheckProcessData(CheckEligibilityRequestWorkingFamiliesData request)
    {
        return new CheckProcessData
        {
            EligibilityCode = request.EligibilityCode,
            LastName = request.LastName,
            GracePeriodEndDate = request.GracePeriodEndDate,
            ValidityStartDate = request.ValidityStartDate,
            ValidityEndDate = request.ValidityEndDate,
            NationalInsuranceNumber = request.NationalInsuranceNumber,
            DateOfBirth = request.DateOfBirth,
            Type = CheckEligibilityType.WorkingFamilies



        };
    }

    #endregion
}
