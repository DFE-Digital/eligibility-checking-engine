using AutoFixture;
using AutoMapper;
using CheckYourEligibility.API.Adapters;
using CheckYourEligibility.API.Boundary.Requests;
using CheckYourEligibility.API.Boundary.Requests.DWP;
using CheckYourEligibility.API.Boundary.Responses;
using CheckYourEligibility.API.Data.Mappings;
using CheckYourEligibility.API.Domain;
using CheckYourEligibility.API.Domain.Enums;
using CheckYourEligibility.API.Gateways;
using CheckYourEligibility.API.Gateways.Factories;
using CheckYourEligibility.API.Gateways.Interfaces;
using CheckYourEligibility.API.Services;
using CheckYourEligibility.API.Helpers;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Newtonsoft.Json;
using System.Globalization;
using System.Net;

namespace CheckYourEligibility.API.Tests;

public class CheckingEngineGatewayTests : TestBase.TestBase

{
    private IConfiguration _configuration;

    private IEligibilityCheckContext _fakeInMemoryDb;

    private HashGateway _hashGateway;

    private IMapper _mapper;

    private Mock<IAudit> _moqAudit;

    private Mock<IEcsAdapter> _moqEcsGateway;

    private Mock<ILocalAuthority> _localAuthority;

    private Mock<IEligibilityPolicy> _eligibilityPolicy;

    private Mock<IWorkingFamiliesEvent> _moqWorkingFamiliesEventGateway;

    private Mock<IDwpAdapter> _moqDwpGateway;

    private Mock<IStorageQueue> _moqStorageQueueGateway;

    private Mock<IWorkingFamiliesTestScenarioFactory> _moqWFTestScenarioFactory;

    private Mock<IStandardCheckTestScenarioFactory> _moqStandardTestScenarioFactory;

    private CheckingEngineGateway _sut;

    [SetUp]
    public async Task Setup()
    {
        _fixture.Customize<WorkingFamiliesEvent>(eventFixture => eventFixture.With(item => item.IsDeleted, false));
        var options = TestDbOptions.Create(nameof(CheckingEngineGatewayTests));

        _fakeInMemoryDb = new EligibilityCheckContext(options);

        // Ensure database is created and clean
        var context = (EligibilityCheckContext)_fakeInMemoryDb;
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();

        var config = new MapperConfiguration(cfg => cfg.AddProfile<MappingProfile>());
        _mapper = config.CreateMapper();
        var configForSmsApi = new Dictionary<string, string>
        {
            { "BulkEligibilityCheckLimit", "250" },
            { "QueueFsmCheckStandard", "notSet" },
            { "QueueFsmCheckBulk", "notSet" },
            { "HashCheckDays", "7" },
            { "Dwp:UseEcsforChecksWF", "false" },
            { "WorkingFamiliesDualRunning:isEnabled", "false"},
            { "TestData:WFTestCodePrefix", "9" },
            // DefaultEligibilityPolicies mock config
            { "Dwp:DefaultEligibilityPolicies:FreeSchoolMeals:Criteria", "standard" },
            { "Dwp:DefaultEligibilityPolicies:FreeSchoolMeals:Threshold", "61667" },
            { "Dwp:DefaultEligibilityPolicies:EarlyYearPupilPremium:Criteria", "standard" },
            { "Dwp:DefaultEligibilityPolicies:EarlyYearPupilPremium:Threshold", "61667" },
            { "Dwp:DefaultEligibilityPolicies:TwoYearOffer:Criteria", "standard" },
            { "Dwp:DefaultEligibilityPolicies:TwoYearOffer:Threshold", "128334" },
            { "HomeOffice:CheckTypes:FreeSchoolMeals", "true" },
            { "HomeOffice:CheckTypes:EarlyYearPupilPremium", "true" },
            { "HomeOffice:CheckTypes:TwoYearOffer", "false" }
        };
        _configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(configForSmsApi)
            .Build();
        var webJobsConnection =
            "DefaultEndpointsProtocol=https;AccountName=none;AccountKey=none;EndpointSuffix=core.windows.net";

        _moqEcsGateway = new Mock<IEcsAdapter>(MockBehavior.Strict);
        _moqDwpGateway = new Mock<IDwpAdapter>(MockBehavior.Strict);
        _localAuthority = new Mock<ILocalAuthority>(MockBehavior.Strict);
        _eligibilityPolicy = new Mock<IEligibilityPolicy>(MockBehavior.Strict);
        _moqStorageQueueGateway = new Mock<IStorageQueue>();
        _moqWorkingFamiliesEventGateway = new Mock<IWorkingFamiliesEvent>(MockBehavior.Strict);
        _moqAudit = new Mock<IAudit>(MockBehavior.Strict);
        _moqWFTestScenarioFactory = new Mock<IWorkingFamiliesTestScenarioFactory>(MockBehavior.Strict);
        _moqStandardTestScenarioFactory = new Mock<IStandardCheckTestScenarioFactory>(MockBehavior.Strict);
        _hashGateway = new HashGateway(new NullLoggerFactory(), _fakeInMemoryDb, _configuration, _moqAudit.Object);

        _sut = CreateCheckingEngineGateway();
    }

    [TearDown]
    public async Task Teardown()
    {
        var context = (EligibilityCheckContext)_fakeInMemoryDb;
        await context.Database.EnsureDeletedAsync();
    }

    [Test]
    public async Task GetOrganisationEligibilityPolicyAsync_Returns_LA_Policy_If_Exists()
    {
        // Arrange
        int laId = 123;
        var expectedPolicy = new EligibilityPolicy
        {
            ID = 1,
            CheckType = CheckEligibilityType.FreeSchoolMeals,
            EligibilityCriteria = EligibilityCriteria.expanded,
            UniversalCreditThreshold = 123.45,
            IsDeleted = false
        };

        _localAuthority.Setup(x => x.GetEligibilityPolicyIdForTypeAsync(laId, CheckEligibilityType.FreeSchoolMeals, null)).ReturnsAsync(1);
        _eligibilityPolicy.Setup(x => x.GeEligibilityPolicyByIdAsync(1, null)).ReturnsAsync(expectedPolicy);

        // Act
        var result = _sut.GetType()
            .GetMethod("GetOrganisationEligibilityPolicyAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            .Invoke(_sut, new object[] { "local-authority", laId, CheckEligibilityType.FreeSchoolMeals, null }) as Task<EligibilityPolicy>;
        var policy = await result;

        // Assert
        policy.Should().NotBeNull();
        policy.CheckType.Should().Be(CheckEligibilityType.FreeSchoolMeals);
        policy.EligibilityCriteria.Should().Be(EligibilityCriteria.expanded);
        policy.UniversalCreditThreshold.Should().Be(123.45);
    }

    [Test]
    public async Task GetOrganisationEligibilityPolicyAsync_Returns_Default_If_orgId_Zero()
    {
        // Arrange
        int laId = 0;

        // Act
        var result = _sut.GetType()
            .GetMethod("GetOrganisationEligibilityPolicyAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            .Invoke(_sut, new object[] { "local-authority", laId, CheckEligibilityType.FreeSchoolMeals, null }) as Task<EligibilityPolicy>;
        var policy = await result;

        // Assert
        policy.Should().NotBeNull();
        policy.CheckType.Should().Be(CheckEligibilityType.FreeSchoolMeals);
        policy.EligibilityCriteria.Should().Be(EligibilityCriteria.standard);
        policy.IsDeleted.Should().BeFalse();
    }

    [Test]
    public async Task GetOrganisationEligibilityPolicyAsync_Returns_Default_If_Policy_Not_Found()
    {
        // Arrange
        int laId = 123;
        _localAuthority.Setup(x => x.GetEligibilityPolicyIdForTypeAsync(laId, CheckEligibilityType.FreeSchoolMeals, null)).ReturnsAsync((int)0);
        _eligibilityPolicy.Setup(x => x.GeEligibilityPolicyByIdAsync(null, null)).ReturnsAsync((EligibilityPolicy)null);

        // Act
        var result = _sut.GetType()
            .GetMethod("GetOrganisationEligibilityPolicyAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            .Invoke(_sut, new object[] { "local-authority", laId, CheckEligibilityType.FreeSchoolMeals, null }) as Task<EligibilityPolicy>;
        var policy = await result;

        // Assert
        policy.Should().NotBeNull();
        policy.CheckType.Should().Be(CheckEligibilityType.FreeSchoolMeals);
        policy.EligibilityCriteria.Should().Be(EligibilityCriteria.standard);
    }

    [Test]
    public async Task GetOrganisationEligibilityPolicyAsync()
    {
        // Act
        var result = _sut.GetType()
            .GetMethod("GetOrganisationEligibilityPolicyAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            .Invoke(_sut, new object[] { "multi-academy-trust", 123, CheckEligibilityType.FreeSchoolMeals, null }) as Task<EligibilityPolicy>;
        var policy = await result;

        // Assert
        policy.Should().NotBeNull();
        policy.CheckType.Should().Be(CheckEligibilityType.FreeSchoolMeals);
        policy.EligibilityCriteria.Should().Be(EligibilityCriteria.standard);
    }

    [Test]
    public async Task Given_InValidRequest_Process_Should_Return_null()
    {
        // Arrange
        var request = _fixture.Create<Guid>().ToString();

        // Act
        var (status, tier) = await _sut.ProcessCheckAsync(request);

        // Assert
        status.Should().BeNull();
        tier.Should().BeNull();
    }

    [Test]
    public async Task Given_validRequest_Process_Should_Return_updatedStatus_parentNotFound()
    {
        // Arrange

        var item = _fixture.Create<EligibilityCheck>();
        item.EligibilityCheckID = Guid.NewGuid().ToString();
        var citizenResponse = _fixture.Create<CAPICitizenResponse>();
        citizenResponse.CheckEligibilityStatus = CheckEligibilityStatus.parentNotFound;
        citizenResponse.Guid = string.Empty;
        item.Type = CheckEligibilityType.FreeSchoolMeals;
        item.Status = CheckEligibilityStatus.queuedForProcessing;
        item.IsDeleted = false;
        var fsm = _fixture.Create<CheckEligibilityRequestData>();
        fsm.DateOfBirth = "1990-01-01";
        var dataItem = GetCheckProcessData(fsm);
        item.CheckData = JsonConvert.SerializeObject(dataItem);

        _fakeInMemoryDb.CheckEligibilities.Add(item);
        await _fakeInMemoryDb.SaveChangesAsync();
        _moqEcsGateway.Setup(x => x.UseEcsforChecks).Returns("false");
        _moqDwpGateway.Setup(x => x.GetCitizen(It.IsAny<CitizenMatchRequest>(), It.IsAny<CheckEligibilityType>(), It.IsAny<string>()))
            .ReturnsAsync(citizenResponse);
        _moqAudit.Setup(x => x.AuditAdd(It.IsAny<AuditData>(), null)).ReturnsAsync("");

        // Act
        var (status, tier) = await _sut.ProcessCheckAsync(item.EligibilityCheckID);

        // Assert
        status.Should().Be(CheckEligibilityStatus.parentNotFound);
    }

    [Test]
    public async Task Given_validRequest_HMRC_InvalidNI_Process_Should_Return_updatedStatus_parentNotFound()
    {
        // Arrange
        var item = _fixture.Create<EligibilityCheck>();
        item.IsDeleted = false;
        item.EligibilityCheckID = Guid.NewGuid().ToString();
        item.Status = CheckEligibilityStatus.queuedForProcessing;
        // Set navigation properties to null to avoid creating additional entities
        item.EligibilityCheckHash = null;
        item.EligibilityCheckHashID = null;
        item.BulkCheck = null;

        var fsm = _fixture.Create<CheckEligibilityRequestData>();
        CAPICitizenResponse citizenResponse = _fixture.Create<CAPICitizenResponse>();
        citizenResponse.Guid = string.Empty;
        citizenResponse.CheckEligibilityStatus = CheckEligibilityStatus.parentNotFound;
        fsm.DateOfBirth = "1990-01-01";
        fsm.Type = CheckEligibilityType.FreeSchoolMeals; // Force FSM type for this test
        var dataItem = GetCheckProcessData(fsm);
        item.Type = fsm.Type;
        item.CheckData = JsonConvert.SerializeObject(dataItem);
        _fakeInMemoryDb.CheckEligibilities.Add(item);
        _fakeInMemoryDb.SaveChanges();
        _moqEcsGateway.Setup(x => x.UseEcsforChecks).Returns("false");
        _moqDwpGateway.Setup(x => x.GetCitizen(It.IsAny<CitizenMatchRequest>(), It.IsAny<CheckEligibilityType>(), It.IsAny<string>()))
            .ReturnsAsync(citizenResponse);
        _moqAudit.Setup(x => x.AuditAdd(It.IsAny<AuditData>(), null)).ReturnsAsync("");

        // Act
        var (status, trier) = await _sut.ProcessCheckAsync(item.EligibilityCheckID);

        // Assert
        status.Should().Be(CheckEligibilityStatus.parentNotFound);
    }

    [Test]
    public async Task Given_validRequest_DWP_Soap_Process_Should_Return_updatedStatus_Eligible()
    {
        // Arrange
        var item = _fixture.Create<EligibilityCheck>();
        item.IsDeleted = false;
        item.Status = CheckEligibilityStatus.queuedForProcessing;
        var fsm = _fixture.Create<CheckEligibilityRequestData>();
        fsm.Type = CheckEligibilityType.FreeSchoolMeals;
        fsm.DateOfBirth = "1990-01-01";
        var dataItem = GetCheckProcessData(fsm);
        item.Type = fsm.Type;
        item.CheckData = JsonConvert.SerializeObject(dataItem);

        _fakeInMemoryDb.CheckEligibilities.Add(item);
        await _fakeInMemoryDb.SaveChangesAsync();
        _moqEcsGateway.Setup(x => x.UseEcsforChecks).Returns("true");
        var ecsSoapCheckResponse = new SoapCheckResponse { Status = "1", ErrorCode = "0", Qualifier = "" };
        _moqEcsGateway.Setup(x => x.EcsCheck(It.IsAny<CheckProcessData>(), It.IsAny<CheckEligibilityType>(), It.IsAny<string>())).ReturnsAsync(ecsSoapCheckResponse);
        _moqAudit.Setup(x => x.AuditAdd(It.IsAny<AuditData>(), null)).ReturnsAsync("");

        // Act
        var (status, tier) = await _sut.ProcessCheckAsync(item.EligibilityCheckID);

        // Assert
        status.Should().Be(CheckEligibilityStatus.eligible);
    }

    [Test]
    public async Task Given_ECS_Conflict_Process_Should_Return_ECS_Result_Eligible()
    {
        //Arrange
        var capiClaimResponse = _fixture.Create<CAPIClaimResponseBase>();
        var ecsConflict = _fixture.Create<ECSConflict>();
        var capiResult = new StatusCodeResult(StatusCodes.Status404NotFound);
        var ecsSoapCheckResponse = new SoapCheckResponse { Status = "1", ErrorCode = "0", Qualifier = "" };
        var fsm = _fixture.Create<CheckEligibilityRequestData>();
        fsm.DateOfBirth = "1990-01-01";
        var dataItem = GetCheckProcessData(fsm);

        var item = _fixture.Create<EligibilityCheck>();
        item.Type = CheckEligibilityType.FreeSchoolMeals;
        item.CheckData = JsonConvert.SerializeObject(dataItem);
        item.Status = CheckEligibilityStatus.queuedForProcessing;
        item.IsDeleted = false;
        _fakeInMemoryDb.CheckEligibilities.Add(item);

        var audit = _fixture.Create<Audit>();
        audit.TypeID = item.EligibilityCheckID;
        _fakeInMemoryDb.Audits.Add(audit);

        CAPICitizenResponse citizenResponse = _fixture.Create<CAPICitizenResponse>();
        await _fakeInMemoryDb.SaveChangesAsync();
        _moqEcsGateway.Setup(x => x.UseEcsforChecks).Returns("validate");
        _moqEcsGateway.Setup(x => x.EcsCheck(It.IsAny<CheckProcessData>(), It.IsAny<CheckEligibilityType>(), It.IsAny<string>())).ReturnsAsync(ecsSoapCheckResponse);
        _moqDwpGateway.Setup(x => x.GetCitizen(It.IsAny<CitizenMatchRequest>(), It.IsAny<CheckEligibilityType>(), It.IsAny<string>()))
            .ReturnsAsync(citizenResponse);
        _moqDwpGateway.Setup(x => x.GetCitizenClaims(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<CheckEligibilityType>(), It.IsAny<string>(), It.IsAny<EligibilityPolicy>()))
            .ReturnsAsync(capiClaimResponse);
        _moqAudit.Setup(x => x.AuditAdd(It.IsAny<AuditData>(), null)).ReturnsAsync("");

        // Act
        var (status, tier) = await _sut.ProcessCheckAsync(item.EligibilityCheckID);

        //Assert
        // Should return ECS result
        status.Should().Be(CheckEligibilityStatus.eligible);
    }

    [Test]
    public async Task Given_validRequest_DWP_Soap_Process_Should_Return_updatedStatus_notEligible()
    {
        // Arrange
        var item = _fixture.Create<EligibilityCheck>();
        item.IsDeleted = false;
        item.Status = CheckEligibilityStatus.queuedForProcessing;
        var fsm = _fixture.Create<CheckEligibilityRequestData>();
        fsm.DateOfBirth = "1990-01-01";
        var dataItem = GetCheckProcessData(fsm);
        item.Type = CheckEligibilityType.FreeSchoolMeals;
        item.CheckData = JsonConvert.SerializeObject(dataItem);

        _fakeInMemoryDb.CheckEligibilities.Add(item);
        await _fakeInMemoryDb.SaveChangesAsync();
        _moqEcsGateway.Setup(x => x.UseEcsforChecks).Returns("true");
        var ecsSoapCheckResponse = new SoapCheckResponse { Status = "0", ErrorCode = "0", Qualifier = "" };
        _moqEcsGateway.Setup(x => x.EcsCheck(It.IsAny<CheckProcessData>(), It.IsAny<CheckEligibilityType>(), It.IsAny<string>())).ReturnsAsync(ecsSoapCheckResponse);
        _moqAudit.Setup(x => x.AuditAdd(It.IsAny<AuditData>(), null)).ReturnsAsync("");

        // Act
        var (status, tier) = await _sut.ProcessCheckAsync(item.EligibilityCheckID);

        // Assert
        status.Should().Be(CheckEligibilityStatus.notEligible);
    }

    [Test]
    public async Task Given_validRequest_DWP_Soap_Pending_Keep_Checking_Process_Should_Return_updatedStatus_notEligible()
    {
        // Arrange
        var item = _fixture.Create<EligibilityCheck>();
        item.IsDeleted = false;
        item.Status = CheckEligibilityStatus.queuedForProcessing;
        var fsm = _fixture.Create<CheckEligibilityRequestData>();
        fsm.DateOfBirth = "1990-01-01";
        var dataItem = GetCheckProcessData(fsm);
        item.Type = CheckEligibilityType.FreeSchoolMeals;
        item.CheckData = JsonConvert.SerializeObject(dataItem);

        _fakeInMemoryDb.CheckEligibilities.Add(item);
        await _fakeInMemoryDb.SaveChangesAsync();
        _moqEcsGateway.Setup(x => x.UseEcsforChecks).Returns("true");
        var ecsSoapCheckResponse = new SoapCheckResponse { Status = "0", ErrorCode = "0", Qualifier = "Pending - Keep checking" };
        _moqEcsGateway.Setup(x => x.EcsCheck(It.IsAny<CheckProcessData>(), It.IsAny<CheckEligibilityType>(), It.IsAny<string>())).ReturnsAsync(ecsSoapCheckResponse);
        _moqAudit.Setup(x => x.AuditAdd(It.IsAny<AuditData>(), null)).ReturnsAsync("");

        // Act
        var (status, tier) = await _sut.ProcessCheckAsync(item.EligibilityCheckID);

        // Assert
        status.Should().Be(CheckEligibilityStatus.notEligible);
    }

    [Test]
    public async Task Given_validRequest_DWP_Soap_Manual_Process_Process_Should_Return_updatedStatus_notEligible()
    {
        // Arrange
        var item = _fixture.Create<EligibilityCheck>();
        item.IsDeleted = false;
        item.Status = CheckEligibilityStatus.queuedForProcessing;
        var fsm = _fixture.Create<CheckEligibilityRequestData>();
        fsm.DateOfBirth = "1990-01-01";
        var dataItem = GetCheckProcessData(fsm);
        item.Type = CheckEligibilityType.FreeSchoolMeals;
        item.CheckData = JsonConvert.SerializeObject(dataItem);

        _fakeInMemoryDb.CheckEligibilities.Add(item);
        await _fakeInMemoryDb.SaveChangesAsync();
        _moqEcsGateway.Setup(x => x.UseEcsforChecks).Returns("true");
        var ecsSoapCheckResponse = new SoapCheckResponse { Status = "0", ErrorCode = "0", Qualifier = "Manual process" };
        _moqEcsGateway.Setup(x => x.EcsCheck(It.IsAny<CheckProcessData>(), It.IsAny<CheckEligibilityType>(), It.IsAny<string>())).ReturnsAsync(ecsSoapCheckResponse);
        var result = new StatusCodeResult(StatusCodes.Status200OK);
        _moqAudit.Setup(x => x.AuditAdd(It.IsAny<AuditData>(), null)).ReturnsAsync("");

        // Act
        var (status, tier) = await _sut.ProcessCheckAsync(item.EligibilityCheckID);

        // Assert
        status.Should().Be(CheckEligibilityStatus.notEligible);
    }

    [Test]
    public async Task Given_validRequest_DWP_Soap_Process_Should_Return_updatedStatus_parentNotFound()
    {
        // Arrange
        var item = _fixture.Create<EligibilityCheck>();
        item.IsDeleted = false;
        item.Status = CheckEligibilityStatus.queuedForProcessing;
        var fsm = _fixture.Create<CheckEligibilityRequestData>();
        fsm.DateOfBirth = "1990-01-01";
        var dataItem = GetCheckProcessData(fsm);
        item.Type = CheckEligibilityType.FreeSchoolMeals;
        item.CheckData = JsonConvert.SerializeObject(dataItem);
        _fakeInMemoryDb.CheckEligibilities.Add(item);
        await _fakeInMemoryDb.SaveChangesAsync();
        _moqEcsGateway.Setup(x => x.UseEcsforChecks).Returns("true");
        var ecsSoapCheckResponse = new SoapCheckResponse
        { Status = "0", ErrorCode = "0", Qualifier = "No Trace - Check data" };
        _moqEcsGateway.Setup(x => x.EcsCheck(It.IsAny<CheckProcessData>(), It.IsAny<CheckEligibilityType>(), It.IsAny<string>())).ReturnsAsync(ecsSoapCheckResponse);
        //_moqDwpGateway.Setup(x => x.GetCitizenClaims(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(result);
        _moqAudit.Setup(x => x.AuditAdd(It.IsAny<AuditData>(), null)).ReturnsAsync("");

        // Act
        var (status, tier) = await _sut.ProcessCheckAsync(item.EligibilityCheckID);

        // Assert
        status.Should().Be(CheckEligibilityStatus.parentNotFound);
    }

    [Test]
    public async Task Given_validRequest_DWP_Soap_Process_Should_Return_Null_Error()
    {
        // Arrange
        var item = _fixture.Create<EligibilityCheck>();
        item.IsDeleted = false;
        item.Status = CheckEligibilityStatus.queuedForProcessing;
        var fsm = _fixture.Create<CheckEligibilityRequestData>();
        fsm.Type = CheckEligibilityType.FreeSchoolMeals;
        fsm.DateOfBirth = "1990-01-01";
        var dataItem = GetCheckProcessData(fsm);
        item.Type = fsm.Type;
        item.CheckData = JsonConvert.SerializeObject(dataItem);
        _fakeInMemoryDb.CheckEligibilities.Add(item);
        await _fakeInMemoryDb.SaveChangesAsync();
        _moqEcsGateway.Setup(x => x.UseEcsforChecks).Returns("true");

        _moqEcsGateway.Setup(x => x.EcsCheck(It.IsAny<CheckProcessData>(), It.IsAny<CheckEligibilityType>(), It.IsAny<string>())).ReturnsAsync(value: null);
        _moqAudit.Setup(x => x.AuditAdd(It.IsAny<AuditData>(), null)).ReturnsAsync("");

        // Act
        var (status, tier) = await _sut.ProcessCheckAsync(item.EligibilityCheckID);

        // Assert
        status.Should().Be(CheckEligibilityStatus.queuedForProcessing);
    }

    [Test]
    public async Task Given_validRequest_DWP_Soap_Process_Should_Return_updatedStatus_Error()
    {
        // Arrange
        var item = _fixture.Create<EligibilityCheck>();
        item.IsDeleted = false;
        item.Status = CheckEligibilityStatus.queuedForProcessing;
        var fsm = _fixture.Create<CheckEligibilityRequestData>();
        fsm.DateOfBirth = "1990-01-01";
        var dataItem = GetCheckProcessData(fsm);
        item.Type = CheckEligibilityType.FreeSchoolMeals;
        item.CheckData = JsonConvert.SerializeObject(dataItem);

        _fakeInMemoryDb.CheckEligibilities.Add(item);
        await _fakeInMemoryDb.SaveChangesAsync();
        _moqEcsGateway.Setup(x => x.UseEcsforChecks).Returns("true");
        var ecsSoapCheckResponse = new SoapCheckResponse
        { Status = "0", ErrorCode = "-1", Qualifier = "refer to admin" };
        _moqEcsGateway.Setup(x => x.EcsCheck(It.IsAny<CheckProcessData>(), It.IsAny<CheckEligibilityType>(), It.IsAny<string>())).ReturnsAsync(ecsSoapCheckResponse);

        _moqAudit.Setup(x => x.AuditAdd(It.IsAny<AuditData>(), null)).ReturnsAsync("");

        // Act
        var (status, tier) = await _sut.ProcessCheckAsync(item.EligibilityCheckID);

        // Assert
        status.Should().Be(CheckEligibilityStatus.queuedForProcessing);
    }

    [Test]
    public async Task Given_validRequest_DWP_Process_Should_Return_updatedStatus_Eligible()
    {
        // Arrange
        CAPICitizenResponse citizenResponse = _fixture.Create<CAPICitizenResponse>();
        CAPIClaimResponseBase capiClaimResponse = _fixture.Create<CAPIClaimResponseBase>();
        capiClaimResponse.ResponseCode = HttpStatusCode.OK;
        var item = _fixture.Create<EligibilityCheck>();
        item.EligibilityCheckID = Guid.NewGuid().ToString();
        item.IsDeleted = false;
        item.Status = CheckEligibilityStatus.queuedForProcessing;
        var fsm = _fixture.Create<CheckEligibilityRequestData>();
        fsm.DateOfBirth = "1990-01-01";
        var dataItem = GetCheckProcessData(fsm);
        item.Type = CheckEligibilityType.FreeSchoolMeals;
        item.CheckData = JsonConvert.SerializeObject(dataItem);
        _fakeInMemoryDb.CheckEligibilities.Add(item);
        await _fakeInMemoryDb.SaveChangesAsync();
        _moqEcsGateway.Setup(x => x.UseEcsforChecks).Returns("false");
        _moqDwpGateway.Setup(x => x.GetCitizen(It.IsAny<CitizenMatchRequest>(), It.IsAny<CheckEligibilityType>(), It.IsAny<string>()))
            .ReturnsAsync(citizenResponse);

        _moqDwpGateway.Setup(x => x.GetCitizenClaims(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
         It.IsAny<CheckEligibilityType>(), It.IsAny<string>(), It.IsAny<EligibilityPolicy>()))
     .ReturnsAsync(capiClaimResponse);
        _moqAudit.Setup(x => x.AuditAdd(It.IsAny<AuditData>(), null)).ReturnsAsync("");

        // Act
        var (status, tier) = await _sut.ProcessCheckAsync(item.EligibilityCheckID);

        // Assert
        status.Should().Be(CheckEligibilityStatus.eligible);
    }

    [Test]
    public async Task Given_validRequest_DWP_Process_Should_Return_updatedStatus_notEligible()
    {
        // Arrange
        var item = _fixture.Create<EligibilityCheck>();
        item.EligibilityCheckID = Guid.NewGuid().ToString();
        item.IsDeleted = false;
        var citizenResponse = _fixture.Create<CAPICitizenResponse>();
        var capiClaimResponse = _fixture.Create<CAPIClaimResponseBase>();
        capiClaimResponse.ResponseCode = HttpStatusCode.NotFound;
        item.Status = CheckEligibilityStatus.queuedForProcessing;
        var fsm = _fixture.Create<CheckEligibilityRequestData>();
        fsm.DateOfBirth = "1990-01-01";
        var dataItem = GetCheckProcessData(fsm);
        item.Type = CheckEligibilityType.FreeSchoolMeals;
        item.CheckData = JsonConvert.SerializeObject(dataItem);
        _fakeInMemoryDb.CheckEligibilities.Add(item);
        await _fakeInMemoryDb.SaveChangesAsync();
        _moqEcsGateway.Setup(x => x.UseEcsforChecks).Returns("false");
        _moqDwpGateway.Setup(x => x.GetCitizen(It.IsAny<CitizenMatchRequest>(), It.IsAny<CheckEligibilityType>(), It.IsAny<string>()))
            .ReturnsAsync(citizenResponse);
        _moqDwpGateway.Setup(x => x.GetCitizenClaims(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
         It.IsAny<CheckEligibilityType>(), It.IsAny<string>(), It.IsAny<EligibilityPolicy>()))
     .ReturnsAsync(capiClaimResponse);
        _moqAudit.Setup(x => x.AuditAdd(It.IsAny<AuditData>(), null)).ReturnsAsync("");

        // Act
        var (status, tier) = await _sut.ProcessCheckAsync(item.EligibilityCheckID);

        // Assert
        status.Should().Be(CheckEligibilityStatus.notEligible);
    }

    [TestCase(HttpStatusCode.InternalServerError, CheckEligibilityStatus.queuedForProcessing)]
    [TestCase(HttpStatusCode.UnprocessableEntity, CheckEligibilityStatus.parentNotFound)]
    public async Task Given_validRequest_DWP_Citizen_Claim_Request_Throws_Error_Process_Should_Return_checkStatus(
    HttpStatusCode capiStatusCode,
    CheckEligibilityStatus checkStatus)
    {
        // Arrange
        var capiClaimResponse = _fixture.Create<CAPIClaimResponseBase>();
        capiClaimResponse.ResponseCode = capiStatusCode;
        capiClaimResponse.ErrorCode = "STE20";

        var item = _fixture.Create<EligibilityCheck>();
        item.IsDeleted = false;
        item.EligibilityCheckID = Guid.NewGuid().ToString();
        item.Status = CheckEligibilityStatus.queuedForProcessing;

        var fsm = _fixture.Create<CheckEligibilityRequestData>();
        fsm.DateOfBirth = "1990-01-01";

        var dataItem = GetCheckProcessData(fsm);
        item.Type = CheckEligibilityType.FreeSchoolMeals;
        item.CheckData = JsonConvert.SerializeObject(dataItem);

        var citizenResponse = _fixture.Create<CAPICitizenResponse>();
        citizenResponse.ResponseCode = HttpStatusCode.OK;

        _fakeInMemoryDb.CheckEligibilities.Add(item);
        await _fakeInMemoryDb.SaveChangesAsync();

        _moqEcsGateway
            .Setup(x => x.UseEcsforChecks)
            .Returns("false");

        _moqDwpGateway
            .Setup(x => x.GetCitizen(
                It.IsAny<CitizenMatchRequest>(),
                It.IsAny<CheckEligibilityType>(),
                It.IsAny<string>()))
            .ReturnsAsync(citizenResponse);

        _moqDwpGateway
            .Setup(x => x.GetCitizenClaims(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CheckEligibilityType>(),
                It.IsAny<string>(),
                It.IsAny<EligibilityPolicy>()))
            .ReturnsAsync(capiClaimResponse);

        _moqAudit
            .Setup(x => x.AuditAdd(It.IsAny<AuditData>(), null))
            .ReturnsAsync("");

        // Act
        var (status, tier) = await _sut.ProcessCheckAsync(item.EligibilityCheckID);

        // Assert
        status.Should().Be(checkStatus);

        var updatedCheck = _fakeInMemoryDb.CheckEligibilities
            .First(x => x.EligibilityCheckID == item.EligibilityCheckID);

        var checkData =
            JsonConvert.DeserializeObject<CheckProcessData>(updatedCheck.CheckData);

        checkData.Should().NotBeNull();
        checkData!.ErrorCode.Should().Be("STE20");
    }

    [TestCase(HttpStatusCode.InternalServerError, CheckEligibilityStatus.queuedForProcessing)]
    [TestCase(HttpStatusCode.UnprocessableEntity, CheckEligibilityStatus.parentNotFound)]
    public async Task Given_validRequest_DWP_Citizen_Request_Throws_Error_Process_Should_Return_checkStatus(HttpStatusCode capiStatusCode, CheckEligibilityStatus checkStatus)
    {
        // Arrange
        CAPICitizenResponse citizenResponse = _fixture.Create<CAPICitizenResponse>();
        citizenResponse.ResponseCode = capiStatusCode;
        citizenResponse.Guid = string.Empty;
        citizenResponse.CheckEligibilityStatus = CheckEligibilityStatus.error;
        citizenResponse.ErrorCode = "STE10";

        var item = _fixture.Create<EligibilityCheck>();
        item.IsDeleted = false;
        item.Status = CheckEligibilityStatus.queuedForProcessing;
        item.EligibilityCheckID = Guid.NewGuid().ToString();

        var fsm = _fixture.Create<CheckEligibilityRequestData>();
        fsm.DateOfBirth = "1990-01-01";
        fsm.Type = CheckEligibilityType.FreeSchoolMeals;

        var dataItem = GetCheckProcessData(fsm);
        item.Type = fsm.Type;
        item.CheckData = JsonConvert.SerializeObject(dataItem);
        _fakeInMemoryDb.CheckEligibilities.Add(item);
        await _fakeInMemoryDb.SaveChangesAsync();

        _moqEcsGateway.Setup(x => x.UseEcsforChecks).Returns("false");

        _moqDwpGateway.Setup(x => x.GetCitizen(It.IsAny<CitizenMatchRequest>(), It.IsAny<CheckEligibilityType>(), It.IsAny<string>()))
            .ReturnsAsync(citizenResponse);

        _moqAudit.Setup(x => x.AuditAdd(It.IsAny<AuditData>(), null)).ReturnsAsync("");

        // Act
        var (status, tier) = await _sut.ProcessCheckAsync(item.EligibilityCheckID);

        // Assert
        status.Should().Be(checkStatus);

        var updatedCheck = _fakeInMemoryDb.CheckEligibilities
            .First(x => x.EligibilityCheckID == item.EligibilityCheckID);

        var checkData =
            JsonConvert.DeserializeObject<CheckProcessData>(updatedCheck.CheckData);

        checkData.Should().NotBeNull();
        checkData!.ErrorCode.Should().Be("STE10");
    }

    [TestCase(HttpStatusCode.InternalServerError, CheckEligibilityStatus.queuedForProcessing)]
    [TestCase(HttpStatusCode.UnprocessableEntity, CheckEligibilityStatus.parentNotFound)]
    public async Task Given_validRequest_DWP_Citizen_Request_With_No_ErrorCode_Should_Default_To_STE50(HttpStatusCode capiStatusCode, CheckEligibilityStatus checkStatus)
    {
        // Arrange
        CAPICitizenResponse citizenResponse = _fixture.Create<CAPICitizenResponse>();
        citizenResponse.ResponseCode = capiStatusCode;
        citizenResponse.Guid = string.Empty;
        citizenResponse.CheckEligibilityStatus = CheckEligibilityStatus.error;
        citizenResponse.ErrorCode = null;

        var item = _fixture.Create<EligibilityCheck>();
        item.IsDeleted = false;
        item.Status = CheckEligibilityStatus.queuedForProcessing;
        item.EligibilityCheckID = Guid.NewGuid().ToString();

        var fsm = _fixture.Create<CheckEligibilityRequestData>();
        fsm.DateOfBirth = "1990-01-01";
        fsm.Type = CheckEligibilityType.FreeSchoolMeals;

        var dataItem = GetCheckProcessData(fsm);
        item.Type = fsm.Type;
        item.CheckData = JsonConvert.SerializeObject(dataItem);
        _fakeInMemoryDb.CheckEligibilities.Add(item);
        await _fakeInMemoryDb.SaveChangesAsync();

        _moqEcsGateway.Setup(x => x.UseEcsforChecks).Returns("false");

        _moqDwpGateway.Setup(x => x.GetCitizen(It.IsAny<CitizenMatchRequest>(), It.IsAny<CheckEligibilityType>(), It.IsAny<string>()))
            .ReturnsAsync(citizenResponse);

        _moqAudit.Setup(x => x.AuditAdd(It.IsAny<AuditData>(), null)).ReturnsAsync("");

        // Act
        var (status, tier) = await _sut.ProcessCheckAsync(item.EligibilityCheckID);

        // Assert
        status.Should().Be(checkStatus);

        var updatedCheck = _fakeInMemoryDb.CheckEligibilities
            .First(x => x.EligibilityCheckID == item.EligibilityCheckID);

        var checkData =
            JsonConvert.DeserializeObject<CheckProcessData>(updatedCheck.CheckData);

        checkData.Should().NotBeNull();
        checkData!.ErrorCode.Should().Be("STE50");
    }

    [Test]
    public async Task Given_validRequest_HO_InvalidNASS_Process_Should_Return_updatedStatus_parentNotFound()
    {
        // Arrange
        var item = _fixture.Create<EligibilityCheck>();
        item.Status = CheckEligibilityStatus.queuedForProcessing;
        item.IsDeleted = false;
        var fsm = _fixture.Create<CheckEligibilityRequestData>();
        fsm.DateOfBirth = "1990-01-01";
        fsm.NationalInsuranceNumber = null;
        var dataItem = GetCheckProcessData(fsm);
        item.Type = CheckEligibilityType.FreeSchoolMeals;
        item.CheckData = JsonConvert.SerializeObject(dataItem);
        _fakeInMemoryDb.CheckEligibilities.Add(item);
        await _fakeInMemoryDb.SaveChangesAsync();
        _moqAudit.Setup(x => x.AuditAdd(It.IsAny<AuditData>(), null)).ReturnsAsync("");

        // Act
        var (status, tier) = await _sut.ProcessCheckAsync(item.EligibilityCheckID);

        // Assert
        status.Should().Be(CheckEligibilityStatus.parentNotFound);
        tier.Should().BeNull();
    }

    [Test]
    public async Task Given_validRequest_HMRC_Process_Should_Return_updatedStatus_eligible()
    {
        // Arrange
        var item = _fixture.Create<EligibilityCheck>();
        item.IsDeleted = false;
        item.Status = CheckEligibilityStatus.queuedForProcessing;
        var fsm = _fixture.Create<CheckEligibilityRequestData>();
        fsm.DateOfBirth = "1990-01-01";
        var dataItem = GetCheckProcessData(fsm);
        item.Type = CheckEligibilityType.FreeSchoolMeals;
        item.CheckData = JsonConvert.SerializeObject(dataItem);

        _fakeInMemoryDb.CheckEligibilities.Add(item);
        _fakeInMemoryDb.FreeSchoolMealsHMRC.Add(new FreeSchoolMealsHMRC
        {
            FreeSchoolMealsHMRCID = fsm.NationalInsuranceNumber,
            Surname = fsm.LastName,
            DateOfBirth = DateTime.ParseExact(fsm.DateOfBirth, "yyyy-MM-dd", null, DateTimeStyles.None)
        });
        await _fakeInMemoryDb.SaveChangesAsync();
        _moqAudit.Setup(x => x.AuditAdd(It.IsAny<AuditData>(), null)).ReturnsAsync("");

        // Act
        var (status, tier) = await _sut.ProcessCheckAsync(item.EligibilityCheckID);

        // Assert
        status.Should().Be(CheckEligibilityStatus.eligible);
    }

    [Test]
    public async Task Given_SurnameCharacterMatchFails_HMRC_Process_Should_Return_updatedStatus_parentNotFound()
    {
        // Arrange
        CAPICitizenResponse citizenResponse = _fixture.Create<CAPICitizenResponse>();
        citizenResponse.CheckEligibilityStatus = CheckEligibilityStatus.parentNotFound;
        citizenResponse.Guid = string.Empty;

        var item = _fixture.Create<EligibilityCheck>();
        item.EligibilityCheckID = Guid.NewGuid().ToString();
        var fsm = _fixture.Create<CheckEligibilityRequestData>();
        item.Status = CheckEligibilityStatus.queuedForProcessing;
        fsm.DateOfBirth = "1990-01-01";
        var surnamevalid = "simpson";
        var surnameInvalid = "x" + surnamevalid;
        var dataItem = GetCheckProcessData(fsm);
        item.Type = CheckEligibilityType.FreeSchoolMeals;
        item.CheckData = JsonConvert.SerializeObject(dataItem);
        item.Status = CheckEligibilityStatus.queuedForProcessing;
        item.IsDeleted = false;

        _fakeInMemoryDb.CheckEligibilities.Add(item);
        _fakeInMemoryDb.FreeSchoolMealsHMRC.Add(new FreeSchoolMealsHMRC
        {
            FreeSchoolMealsHMRCID = fsm.NationalInsuranceNumber,
            Surname = surnameInvalid,
            DateOfBirth =
                DateTime.ParseExact(dataItem.DateOfBirth, "yyyy-MM-dd", null, DateTimeStyles.None)
        });
        await _fakeInMemoryDb.SaveChangesAsync();
        _moqEcsGateway.Setup(x => x.UseEcsforChecks).Returns("false");
        _moqDwpGateway.Setup(x => x.GetCitizen(It.IsAny<CitizenMatchRequest>(), It.IsAny<CheckEligibilityType>(), It.IsAny<string>()))
            .ReturnsAsync(citizenResponse);
        _moqAudit.Setup(x => x.AuditAdd(It.IsAny<AuditData>(), null)).ReturnsAsync("");

        // Act
        var (status, tier) = await _sut.ProcessCheckAsync(item.EligibilityCheckID);

        // Assert
        status.Should().Be(CheckEligibilityStatus.parentNotFound);
    }

    [Test]
    public async Task Given_SurnameCharacterMatchPasses_HMRC_Process_Should_Return_updatedStatus_eligible()
    {
        // Arrange
        var item = _fixture.Create<EligibilityCheck>();
        item.EligibilityCheckID = Guid.NewGuid().ToString();
        item.Status = CheckEligibilityStatus.queuedForProcessing;
        // Set navigation properties to null to avoid creating additional entities
        item.EligibilityCheckHash = null;
        item.EligibilityCheckHashID = null;
        item.BulkCheck = null;
        item.IsDeleted = false;

        var fsm = _fixture.Create<CheckEligibilityRequestData>();
        fsm.DateOfBirth = "1990-01-01";
        fsm.Type = CheckEligibilityType.FreeSchoolMeals; // Force FSM type for this test
        var surnamevalid = "simpson";
        fsm.LastName = surnamevalid;
        var dataItem = GetCheckProcessData(fsm);
        item.Type = fsm.Type;
        item.CheckData = JsonConvert.SerializeObject(dataItem);

        _fakeInMemoryDb.CheckEligibilities.Add(item);
        _fakeInMemoryDb.FreeSchoolMealsHMRC.Add(new FreeSchoolMealsHMRC
        {
            FreeSchoolMealsHMRCID = dataItem.NationalInsuranceNumber,
            Surname = surnamevalid,
            DateOfBirth = DateTime.ParseExact(dataItem.DateOfBirth, "yyyy-MM-dd", null, DateTimeStyles.None)
        });
        await _fakeInMemoryDb.SaveChangesAsync();
        _moqAudit.Setup(x => x.AuditAdd(It.IsAny<AuditData>(), null)).ReturnsAsync("");

        // Act
        var (status, tier) = await _sut.ProcessCheckAsync(item.EligibilityCheckID);

        // Assert
        status.Should().Be(CheckEligibilityStatus.eligible);
    }

    [TestCase(CheckEligibilityType.FreeSchoolMeals)]
    [TestCase(CheckEligibilityType.EarlyYearPupilPremium)]
    public async Task Given_validRequest_HO_Process_Should_Return_updatedStatus_eligible(
        CheckEligibilityType checkType)
    {
        // Arrange
        var item = _fixture.Create<EligibilityCheck>();
        var fsm = _fixture.Create<CheckEligibilityRequestData>();
        fsm.DateOfBirth = "1990-01-01";
        fsm.NationalInsuranceNumber = string.Empty;

        var dataItem = GetCheckProcessData(fsm);
        item.Type = checkType;
        item.Status = CheckEligibilityStatus.queuedForProcessing;
        item.IsDeleted = false;
        item.CheckData = JsonConvert.SerializeObject(dataItem);

        _fakeInMemoryDb.CheckEligibilities.Add(item);
        _fakeInMemoryDb.FreeSchoolMealsHO.Add(new FreeSchoolMealsHO
        {
            FreeSchoolMealsHOID = "123",
            NASS = dataItem.NationalAsylumSeekerServiceNumber,
            LastName = dataItem.LastName,
            DateOfBirth = DateTime.ParseExact(dataItem.DateOfBirth, "yyyy-MM-dd", null, DateTimeStyles.None)
        });
        await _fakeInMemoryDb.SaveChangesAsync();
        _moqAudit.Setup(x => x.AuditAdd(It.IsAny<AuditData>(), null)).ReturnsAsync("");

        // Act
        var (status, tier) = await _sut.ProcessCheckAsync(item.EligibilityCheckID);

        // Assert
        status.Should().Be(CheckEligibilityStatus.eligible);
        tier.Should().Be(EligibilityTier.targeted);
    }

    [Test]
    public async Task Given_TwoYearOfferRequest_HO_Process_Should_Not_Check_HomeOfficeData()
    {
        // Arrange
        var item = _fixture.Create<EligibilityCheck>();
        var request = _fixture.Create<CheckEligibilityRequestData>();
        request.DateOfBirth = "1990-01-01";
        request.NationalInsuranceNumber = string.Empty;

        var dataItem = GetCheckProcessData(request);
        item.Type = CheckEligibilityType.TwoYearOffer;
        item.Status = CheckEligibilityStatus.queuedForProcessing;
        item.IsDeleted = false;
        item.EligibilityCheckHash = null;
        item.EligibilityCheckHashID = null;
        item.CheckData = JsonConvert.SerializeObject(dataItem);

        _fakeInMemoryDb.CheckEligibilities.Add(item);
        _fakeInMemoryDb.FreeSchoolMealsHO.Add(new FreeSchoolMealsHO
        {
            FreeSchoolMealsHOID = "123",
            NASS = dataItem.NationalAsylumSeekerServiceNumber,
            LastName = dataItem.LastName,
            DateOfBirth = DateTime.ParseExact(dataItem.DateOfBirth, "yyyy-MM-dd", null, DateTimeStyles.None)
        });
        await _fakeInMemoryDb.SaveChangesAsync();
        _moqAudit.Setup(x => x.AuditAdd(It.IsAny<AuditData>(), null)).ReturnsAsync("");

        // Act
        var (status, tier) = await _sut.ProcessCheckAsync(item.EligibilityCheckID);

        // Assert
        status.Should().Be(CheckEligibilityStatus.parentNotFound);
        tier.Should().BeNull();
        _fakeInMemoryDb.EligibilityCheckHashes.Should().BeEmpty();
    }

    [Test]
    public async Task Given_validRequest_Process_Should_Return_updatedStatus_notEligble()
    {
        // Arrange
        var item = _fixture.Create<EligibilityCheck>();
        var wf = _fixture.Create<CheckEligibilityRequestWorkingFamiliesData>();
        wf.DateOfBirth = "2022-01-01";
        wf.NationalInsuranceNumber = "AB123456C";
        wf.EligibilityCode = "50012345678";
        wf.LastName = "smith";
        var dataItem = GetCheckProcessData(wf);
        item.Type = CheckEligibilityType.WorkingFamilies;
        item.Status = CheckEligibilityStatus.queuedForProcessing;
        item.CheckData = JsonConvert.SerializeObject(dataItem);
        item.IsDeleted = false;
        _fakeInMemoryDb.CheckEligibilities.Add(item);

        var wfEvent = _fixture.Create<WorkingFamiliesEvent>();
        wfEvent.EligibilityCode = "50012345678";
        wfEvent.ParentNationalInsuranceNumber = "AB123456C";
        wfEvent.ParentLastName = "smith";
        wfEvent.ParentDateOfBirth = new DateTime(1980, 1, 1);
        wfEvent.ChildDateOfBirth = new DateTime(2022, 1, 1);
        wfEvent.ValidityStartDate = DateTime.Today.AddDays(-2);
        wfEvent.ValidityEndDate = DateTime.Today.AddDays(-1);
        wfEvent.GracePeriodEndDate = DateTime.Today.AddDays(-1);
        _fakeInMemoryDb.WorkingFamiliesEvents.Add(wfEvent);
        await _fakeInMemoryDb.SaveChangesAsync();

        var soapResponse = _fixture.Create<SoapCheckResponse>();
        soapResponse.ParentSurname = "smith";
        soapResponse.ValidityStartDate = DateTime.Today.AddDays(-2).ToString();
        soapResponse.ValidityEndDate = DateTime.Today.AddDays(-1).ToString();
        soapResponse.GracePeriodEndDate = DateTime.Today.AddDays(-1).ToString();
        soapResponse.Qualifier = String.Empty;
        soapResponse.Status = "0";
        soapResponse.ErrorCode = "0";

        _moqEcsGateway.Setup(x => x.UseEcsforChecksWF).Returns("true");
        _moqEcsGateway.Setup(x => x.EcsWFCheck(It.IsAny<CheckProcessData>(), It.IsAny<string>())).ReturnsAsync(soapResponse);
        _moqAudit.Setup(x => x.AuditAdd(It.IsAny<AuditData>(), null)).ReturnsAsync("");

        // Act
        var (status, tier) = await _sut.ProcessCheckAsync(item.EligibilityCheckID);

        // Assert
        status.Should().Be(CheckEligibilityStatus.notEligible);
    }

    [Test]
    public async Task Given_EcsForWorkingFamiliesChecks_Is_Enabled_Process_Should_Use_Ecs_Result()
    {
        _configuration["WorkingFamiliesDualRunning:RecordNonConflictResults"] = "true";
        _configuration["WorkingFamiliesDualRunning:IsEnabled"] = "true";
        _configuration["Dwp:UseEcsforChecksWF"] = "true";

        var item = CreateWorkingFamiliesCheck("50012345678");
        var ecsResponse = new SoapCheckResponse
        {
            Status = "1",
            ErrorCode = "0",
            Qualifier = "Primary ECS qualifier",
            ValidityStartDate = DateTime.Today.AddDays(-1).ToString("yyyy-MM-dd"),
            ValidityEndDate = DateTime.Today.AddDays(1).ToString("yyyy-MM-dd"),
            GracePeriodEndDate = DateTime.Today.AddDays(1).ToString("yyyy-MM-dd")
        };
        _fakeInMemoryDb.CheckEligibilities.Add(item);
        await _fakeInMemoryDb.SaveChangesAsync();

        _moqEcsGateway.Setup(x => x.UseEcsforChecksWF).Returns("true");
        _moqEcsGateway
            .Setup(x => x.EcsWFCheck(It.IsAny<CheckProcessData>(), It.IsAny<string>()))
            .ReturnsAsync(ecsResponse);
        _moqAudit.Setup(x => x.AuditAdd(It.IsAny<AuditData>(), null)).ReturnsAsync("");

        var (status, _) = await _sut.ProcessCheckAsync(item.EligibilityCheckID);

        status.Should().Be(CheckEligibilityStatus.eligible);
        var persistedCheck = await _fakeInMemoryDb.CheckEligibilities
            .SingleAsync(x => x.EligibilityCheckID == item.EligibilityCheckID);
        var persistedCheckData = JsonConvert.DeserializeObject<CheckProcessData>(persistedCheck.CheckData);
        persistedCheckData.Qualifier.Should().Be(ecsResponse.Qualifier);
        persistedCheckData.EcsStatus.Should().Be(ecsResponse.Status);
        persistedCheckData.EcsErrorCode.Should().Be(ecsResponse.ErrorCode);
        _moqEcsGateway.Verify(
            x => x.EcsWFCheck(It.IsAny<CheckProcessData>(), It.IsAny<string>()), Times.Once);
    }

    [Test]
    public async Task Given_WorkingFamiliesDualRunningIsEnabled_Process_Should_Run_Both_Checks_And_Persist_ECE_Result()
    {
        _configuration["WorkingFamiliesDualRunning:RecordNonConflictResults"] = "true";
        _configuration["WorkingFamiliesDualRunning:IsEnabled"] = "true";
        _configuration["Dwp:UseEcsforChecksWF"] = "false";

        _sut = CreateCheckingEngineGateway();

        var item = CreateWorkingFamiliesCheck("50012345678");
        var submittedCheckData = JsonConvert.DeserializeObject<CheckProcessData>(item.CheckData);
        submittedCheckData.ClientIdentifier = "client-123";
        submittedCheckData.Order = 42;
        item.CheckData = JsonConvert.SerializeObject(submittedCheckData);
        var wfEvent = CreateWorkingFamiliesEvent(
            item,
            validityStartDate: DateTime.Today.AddDays(-1),
            validityEndDate: DateTime.Today.AddDays(1),
            gracePeriodEndDate: DateTime.Today.AddDays(1));
        wfEvent.ChildFirstName = "TEST";
        wfEvent.ChildLastName = "TESTER";
        wfEvent.ParentFirstName = "PARENT-TESTER";
        var ecsResponse = new SoapCheckResponse
        {
            Status = "0",
            ErrorCode = "0",
            Qualifier = "",
            ValidityStartDate = DateTime.Today.AddDays(-2).ToString("yyyy-MM-dd"),
            ValidityEndDate = DateTime.Today.AddDays(2).ToString("yyyy-MM-dd"),
            GracePeriodEndDate = DateTime.Today.AddDays(2).ToString("yyyy-MM-dd")
        };
        _fakeInMemoryDb.CheckEligibilities.Add(item);
        _fakeInMemoryDb.WorkingFamiliesEvents.Add(wfEvent);
        await _fakeInMemoryDb.SaveChangesAsync();

        _moqEcsGateway.Setup(x => x.UseEcsforChecksWF).Returns("false");
        _moqEcsGateway
            .Setup(x => x.EcsWFCheck(It.IsAny<CheckProcessData>(), It.IsAny<string>()))
            .ReturnsAsync(ecsResponse);

        var (status, _) = await _sut.ProcessCheckAsync(item.EligibilityCheckID);

        status.Should().Be(CheckEligibilityStatus.eligible);
        _moqEcsGateway.Verify(
            x => x.EcsWFCheck(
                It.Is<CheckProcessData>(data => data.EligibilityCode == submittedCheckData.EligibilityCode),
                string.Empty),
            Times.Once);

        var persistedCheck = await _fakeInMemoryDb.CheckEligibilities
            .SingleAsync(x => x.EligibilityCheckID == item.EligibilityCheckID);
        persistedCheck.Status.Should().Be(CheckEligibilityStatus.eligible);
        persistedCheck.EligibilityCheckHashID.Should().NotBeNullOrEmpty();

        var persistedCheckData = JsonConvert.DeserializeObject<CheckProcessData>(persistedCheck.CheckData);
        persistedCheckData.ValidityStartDate.Should().Be(wfEvent.ValidityStartDate.ToString("yyyy-MM-dd"));
        persistedCheckData.ValidityEndDate.Should().Be(wfEvent.ValidityEndDate.ToString("yyyy-MM-dd"));
        persistedCheckData.GracePeriodEndDate.Should().Be(wfEvent.GracePeriodEndDate.ToString("yyyy-MM-dd"));
        persistedCheckData.LastName.Should().Be(submittedCheckData.LastName);
        persistedCheckData.DateOfBirth.Should().Be(submittedCheckData.DateOfBirth);
        persistedCheckData.NationalInsuranceNumber.Should().Be(submittedCheckData.NationalInsuranceNumber);
        persistedCheckData.EligibilityCode.Should().Be(submittedCheckData.EligibilityCode);
        persistedCheckData.Type.Should().Be(submittedCheckData.Type);
        persistedCheckData.ClientIdentifier.Should().Be(submittedCheckData.ClientIdentifier);
        persistedCheckData.Order.Should().Be(submittedCheckData.Order);

        var hash = await _fakeInMemoryDb.EligibilityCheckHashes
            .SingleAsync(x => x.EligibilityCheckHashID == persistedCheck.EligibilityCheckHashID);
        hash.Hash.Should().Be(submittedCheckData.GetHash());
        hash.Outcome.Should().Be(CheckEligibilityStatus.eligible);

        var dualRunningCheck = await _fakeInMemoryDb.WorkingFamiliesDualRunningChecks
            .SingleAsync(x => x.EligibilityCheckID == item.EligibilityCheckID);
        dualRunningCheck.ECEStatus.Should().Be(CheckEligibilityStatus.eligible.ToString());
        dualRunningCheck.ECSStatus.Should().Be(CheckEligibilityStatus.notEligible.ToString());
        dualRunningCheck.EligibilityCode.Should().Be(submittedCheckData.EligibilityCode);
        dualRunningCheck.ECSQualifier.Should().Be(ecsResponse.Qualifier);
        var dualRunningEcsResponseBody = JsonConvert.DeserializeObject<CheckProcessData>(dualRunningCheck.ECSResponseBody);
        dualRunningEcsResponseBody.Qualifier.Should().Be(ecsResponse.Qualifier);
        dualRunningEcsResponseBody.EcsStatus.Should().Be(ecsResponse.Status);
        dualRunningEcsResponseBody.EcsErrorCode.Should().Be(ecsResponse.ErrorCode);
        dualRunningCheck.ECEResponseBody.Should().Be(persistedCheck.CheckData);
        dualRunningCheck.isConflict.Should().BeTrue();
        dualRunningCheck.AreDatesMatching.Should().BeFalse();
    }

    [TestCase(false, CheckEligibilityStatus.eligible)]
    [TestCase(true, CheckEligibilityStatus.error)]
    public async Task Given_WorkingFamiliesDualRunningIsEnabled_And_UseEcsAsFinalResult_Is_True_Should_Persist_ECS_Result(
        bool eventsTie, CheckEligibilityStatus expectedEceStatus)
    {
        _configuration["WorkingFamiliesDualRunning:RecordNonConflictResults"] = "true";
        _configuration["WorkingFamiliesDualRunning:IsEnabled"] = "true";
        _configuration["Dwp:UseEcsforChecksWF"] = "true";
        _sut = CreateCheckingEngineGateway();

        var item = CreateWorkingFamiliesCheck("50012345678");
        var wfEvent = CreateWorkingFamiliesEvent(
            item,
            validityStartDate: DateTime.Today.AddDays(-1),
            validityEndDate: DateTime.Today.AddDays(1),
            gracePeriodEndDate: DateTime.Today.AddDays(1));
        wfEvent.ChildFirstName = "TEST";
        wfEvent.ChildLastName = "TESTER";
        wfEvent.ParentFirstName = "PARENT-TESTER";
        var ecsResponse = new SoapCheckResponse
        {
            Status = "0",
            ErrorCode = "0",
            Qualifier = "",
            ValidityStartDate = DateTime.Today.AddDays(-2).ToString("yyyy-MM-dd"),
            ValidityEndDate = DateTime.Today.AddDays(-1).ToString("yyyy-MM-dd"),
            GracePeriodEndDate = DateTime.Today.AddDays(-1).ToString("yyyy-MM-dd")
        };

        _fakeInMemoryDb.CheckEligibilities.Add(item);
        _fakeInMemoryDb.WorkingFamiliesEvents.Add(wfEvent);
        if (eventsTie)
        {
            _fakeInMemoryDb.WorkingFamiliesEvents.Add(CreateWorkingFamiliesEvent(item));
        }
        await _fakeInMemoryDb.SaveChangesAsync();

        _moqEcsGateway.Setup(x => x.UseEcsforChecksWF).Returns("true");
        _moqEcsGateway
            .Setup(x => x.EcsWFCheck(It.IsAny<CheckProcessData>(), It.IsAny<string>()))
            .ReturnsAsync(ecsResponse);

        var (status, _) = await _sut.ProcessCheckAsync(item.EligibilityCheckID);

        status.Should().Be(CheckEligibilityStatus.notEligible);

        var persistedCheck = await _fakeInMemoryDb.CheckEligibilities
            .SingleAsync(x => x.EligibilityCheckID == item.EligibilityCheckID);
        persistedCheck.Status.Should().Be(CheckEligibilityStatus.notEligible);
        var persistedCheckData = JsonConvert.DeserializeObject<CheckProcessData>(persistedCheck.CheckData);
        persistedCheckData.ValidityStartDate.Should().Be(ecsResponse.ValidityStartDate);
        persistedCheckData.ValidityEndDate.Should().Be(ecsResponse.ValidityEndDate);
        persistedCheckData.GracePeriodEndDate.Should().Be(ecsResponse.GracePeriodEndDate);

        var hash = await _fakeInMemoryDb.EligibilityCheckHashes
            .SingleAsync(x => x.EligibilityCheckHashID == persistedCheck.EligibilityCheckHashID);
        hash.Outcome.Should().Be(CheckEligibilityStatus.notEligible);
        hash.Source.Should().Be(ProcessEligibilityCheckSource.ECS);

        var dualRunningCheck = await _fakeInMemoryDb.WorkingFamiliesDualRunningChecks
            .SingleAsync(x => x.EligibilityCheckID == item.EligibilityCheckID);
        dualRunningCheck.ECEStatus.Should().Be(expectedEceStatus.ToString());
        dualRunningCheck.ECSStatus.Should().Be(CheckEligibilityStatus.notEligible.ToString());
        var eceResponse = JsonConvert.DeserializeObject<CheckProcessData>(dualRunningCheck.ECEResponseBody);
        eceResponse.ValidityStartDate.Should().Be(eventsTie ? null : wfEvent.ValidityStartDate.ToString("yyyy-MM-dd"));
    }

    [Test]
    public async Task Given_WorkingFamiliesDualRunningIsEnabled_And_RecordNonConflictResults_Is_False_Should_Not_Persist_NonConflict()
    {
        _configuration["WorkingFamiliesDualRunning:RecordNonConflictResults"] = "false";
        _configuration["WorkingFamiliesDualRunning:IsEnabled"] = "true";
        _sut = CreateCheckingEngineGateway();

        var item = CreateWorkingFamiliesCheck("50012345678");
        var wfEvent = CreateWorkingFamiliesEvent(
            item,
            validityStartDate: DateTime.Today.AddDays(-1),
            validityEndDate: DateTime.Today.AddDays(1),
            gracePeriodEndDate: DateTime.Today.AddDays(1));
        wfEvent.ChildFirstName = "TEST";
        wfEvent.ChildLastName = "TESTER";
        wfEvent.ParentFirstName = "PARENT-TESTER";
        var ecsResponse = new SoapCheckResponse
        {
            Status = "1",
            ErrorCode = "0",
            Qualifier = "",
            ValidityStartDate = DateTime.Today.AddDays(-1).ToString("yyyy-MM-dd"),
            ValidityEndDate = DateTime.Today.AddDays(1).ToString("yyyy-MM-dd"),
            GracePeriodEndDate = DateTime.Today.AddDays(1).ToString("yyyy-MM-dd")
        };

        _fakeInMemoryDb.CheckEligibilities.Add(item);
        _fakeInMemoryDb.WorkingFamiliesEvents.Add(wfEvent);
        await _fakeInMemoryDb.SaveChangesAsync();

        _moqEcsGateway.Setup(x => x.UseEcsforChecksWF).Returns("validate");
        _moqEcsGateway
            .Setup(x => x.EcsWFCheck(It.IsAny<CheckProcessData>(), It.IsAny<string>()))
            .ReturnsAsync(ecsResponse);

        var (status, _) = await _sut.ProcessCheckAsync(item.EligibilityCheckID);

        status.Should().Be(CheckEligibilityStatus.eligible);
        (await _fakeInMemoryDb.WorkingFamiliesDualRunningChecks
            .AnyAsync(x => x.EligibilityCheckID == item.EligibilityCheckID)).Should().BeFalse();
    }

    [Test]
    public async Task Given_WorkingFamiliesDualRunningIsEnabled_And_RecordNonConflictResults_Is_False_Should_Persist_Conflict()
    {
        _configuration["WorkingFamiliesDualRunning:RecordNonConflictResults"] = "false";
        _configuration["WorkingFamiliesDualRunning:IsEnabled"] = "true";
        _configuration["Dwp:UseEcsforChecksWF"] = "false";
        _sut = CreateCheckingEngineGateway();

        var item = CreateWorkingFamiliesCheck("50012345678");
        var wfEvent = CreateWorkingFamiliesEvent(
            item,
            validityStartDate: DateTime.Today.AddDays(-1),
            validityEndDate: DateTime.Today.AddDays(1),
            gracePeriodEndDate: DateTime.Today.AddDays(1),
            discretionaryValidityStartDate: DateTime.Today.AddDays(1));
        wfEvent.ChildFirstName = "TEST";
        wfEvent.ChildLastName = "TESTER";
        wfEvent.ParentFirstName = "PARENT-TESTER";
        var ecsResponse = new SoapCheckResponse
        {
            Status = "1",
            ErrorCode = "0",
            Qualifier = "Discretionay Start",
            ValidityStartDate = DateTime.Today.AddDays(-2).ToString("yyyy-MM-dd"),
            ValidityEndDate = DateTime.Today.AddDays(2).ToString("yyyy-MM-dd"),
            GracePeriodEndDate = DateTime.Today.AddDays(2).ToString("yyyy-MM-dd")
        };

        _fakeInMemoryDb.CheckEligibilities.Add(item);
        _fakeInMemoryDb.WorkingFamiliesEvents.Add(wfEvent);
        await _fakeInMemoryDb.SaveChangesAsync();

        _moqEcsGateway.Setup(x => x.UseEcsforChecksWF).Returns("validate");
        _moqEcsGateway
            .Setup(x => x.EcsWFCheck(It.IsAny<CheckProcessData>(), It.IsAny<string>()))
            .ReturnsAsync(ecsResponse);

        var (status, _) = await _sut.ProcessCheckAsync(item.EligibilityCheckID);

        status.Should().Be(CheckEligibilityStatus.notEligible);
        var dualRunningCheck = await _fakeInMemoryDb.WorkingFamiliesDualRunningChecks.SingleAsync(x => x.EligibilityCheckID == item.EligibilityCheckID);
        dualRunningCheck.ECEStatus.Should().Be(CheckEligibilityStatus.notEligible.ToString());
        dualRunningCheck.ECSStatus.Should().Be(CheckEligibilityStatus.eligible.ToString());
        dualRunningCheck.ECSQualifier.Should().Be(ecsResponse.Qualifier);
        dualRunningCheck.isConflict.Should().BeTrue();
        dualRunningCheck.AreDatesMatching.Should().BeFalse();
    }

    [Test]
    public async Task Given_ClientSideTestScenario_Returns_Event_Process_Should_Return_Eligible()
    {
        var item = CreateWorkingFamiliesCheck("90012345678");
        var wfEvent = CreateWorkingFamiliesEvent(item);
        _fakeInMemoryDb.CheckEligibilities.Add(item);
        await _fakeInMemoryDb.SaveChangesAsync();

        _moqWFTestScenarioFactory
            .Setup(x => x.GenerateTestScenarioClientSide(It.IsAny<CheckProcessData>()))
            .Returns(wfEvent);
        _moqEcsGateway.Setup(x => x.UseEcsforChecksWF).Returns("false");
        _moqAudit.Setup(x => x.AuditAdd(It.IsAny<AuditData>(), null)).ReturnsAsync("");

        var (status, _) = await _sut.ProcessCheckAsync(item.EligibilityCheckID);

        status.Should().Be(CheckEligibilityStatus.eligible);
        _moqWFTestScenarioFactory.Verify(
            x => x.GenerateTestScenarioClientSide(It.IsAny<CheckProcessData>()), Times.Once);
        _moqEcsGateway.Verify(x => x.EcsWFCheck(It.IsAny<CheckProcessData>(), It.IsAny<string>()), Times.Never);
    }

    [Test]
    public async Task Given_ClientSideTestScenario_Returns_Null_Process_Should_Return_NotFound()
    {
        var item = CreateWorkingFamiliesCheck("90012345678");
        _fakeInMemoryDb.CheckEligibilities.Add(item);
        await _fakeInMemoryDb.SaveChangesAsync();

        _moqWFTestScenarioFactory
            .Setup(x => x.GenerateTestScenarioClientSide(It.IsAny<CheckProcessData>()))
            .Returns((WorkingFamiliesEvent)null);
        _moqEcsGateway.Setup(x => x.UseEcsforChecksWF).Returns("true");
        _moqAudit.Setup(x => x.AuditAdd(It.IsAny<AuditData>(), null)).ReturnsAsync("");

        var (status, _) = await _sut.ProcessCheckAsync(item.EligibilityCheckID);

        status.Should().Be(CheckEligibilityStatus.notFound);
        _moqEcsGateway.Verify(x => x.EcsWFCheck(It.IsAny<CheckProcessData>(), It.IsAny<string>()), Times.Never);
    }

    [Test]
    public async Task Given_InternalTestScenario_Returns_Event_Process_Should_Return_Eligible()
    {
        var item = CreateWorkingFamiliesCheck("70012345678");
        var wfEvent = CreateWorkingFamiliesEvent(item);
        _fakeInMemoryDb.CheckEligibilities.Add(item);
        await _fakeInMemoryDb.SaveChangesAsync();

        _moqWFTestScenarioFactory
            .Setup(x => x.GenerateTestScenarioInternalSide(It.IsAny<CheckProcessData>(), It.IsAny<DateTime>()))
            .Returns(wfEvent);
        _moqEcsGateway.Setup(x => x.UseEcsforChecksWF).Returns("false");
        _moqAudit.Setup(x => x.AuditAdd(It.IsAny<AuditData>(), null)).ReturnsAsync("");

        var (status, _) = await _sut.ProcessCheckAsync(item.EligibilityCheckID);

        status.Should().Be(CheckEligibilityStatus.eligible);
        _moqWFTestScenarioFactory.Verify(
            x => x.GenerateTestScenarioInternalSide(It.IsAny<CheckProcessData>(), It.IsAny<DateTime>()), Times.Once);
        _moqEcsGateway.Verify(x => x.EcsWFCheck(It.IsAny<CheckProcessData>(), It.IsAny<string>()), Times.Never);
    }

    [Test]
    public async Task Given_InternalTestScenario_Returns_Null_Process_Should_Return_NotFound()
    {
        var item = CreateWorkingFamiliesCheck("70012345678");
        _fakeInMemoryDb.CheckEligibilities.Add(item);
        await _fakeInMemoryDb.SaveChangesAsync();

        _moqWFTestScenarioFactory
            .Setup(x => x.GenerateTestScenarioInternalSide(It.IsAny<CheckProcessData>(), It.IsAny<DateTime>()))
            .Returns((WorkingFamiliesEvent)null);
        _moqEcsGateway.Setup(x => x.UseEcsforChecksWF).Returns("true");
        _moqAudit.Setup(x => x.AuditAdd(It.IsAny<AuditData>(), null)).ReturnsAsync("");

        var (status, _) = await _sut.ProcessCheckAsync(item.EligibilityCheckID);

        status.Should().Be(CheckEligibilityStatus.notFound);
        _moqEcsGateway.Verify(x => x.EcsWFCheck(It.IsAny<CheckProcessData>(), It.IsAny<string>()), Times.Never);
    }

    [Test]
    public async Task Given_validRequest_Process_Should_Return_LastName_From_Request()
    {
        // Arrange
        var requestLastName = "smith";

        var item = _fixture.Create<EligibilityCheck>();
        var wf = _fixture.Create<CheckEligibilityRequestWorkingFamiliesData>();
        wf.DateOfBirth = "2022-01-01";
        wf.NationalInsuranceNumber = "AB123456C";
        wf.EligibilityCode = "50012345678";
        wf.LastName = requestLastName;
        var dataItem = GetCheckProcessData(wf);
        item.Type = CheckEligibilityType.WorkingFamilies;
        item.Status = CheckEligibilityStatus.queuedForProcessing;
        item.IsDeleted = false;
        item.CheckData = JsonConvert.SerializeObject(dataItem);
        _fakeInMemoryDb.CheckEligibilities.Add(item);

        var wfEvent = _fixture.Create<WorkingFamiliesEvent>();
        wfEvent.EligibilityCode = "50012345678";
        wfEvent.ParentNationalInsuranceNumber = "AB123456C";
        wfEvent.ParentLastName = requestLastName;
        wfEvent.ParentDateOfBirth = new DateTime(1980, 1, 1);
        wfEvent.ChildDateOfBirth = new DateTime(2022, 1, 1);
        wfEvent.ValidityStartDate = DateTime.Today.AddDays(-2);
        wfEvent.ValidityEndDate = DateTime.Today.AddDays(-1);
        wfEvent.GracePeriodEndDate = DateTime.Today.AddDays(-1);
        _fakeInMemoryDb.WorkingFamiliesEvents.Add(wfEvent);
        await _fakeInMemoryDb.SaveChangesAsync();

        var soapResponse = _fixture.Create<SoapCheckResponse>();
        soapResponse.Status = "1";
        soapResponse.ErrorCode = "0";
        soapResponse.Qualifier = "";
        soapResponse.ParentSurname = "";
        soapResponse.ValidityStartDate = DateTime.Today.AddDays(-2).ToString();
        soapResponse.ValidityEndDate = DateTime.Today.AddDays(1).ToString();
        soapResponse.GracePeriodEndDate = DateTime.Today.AddDays(1).ToString();

        _moqEcsGateway.Setup(x => x.UseEcsforChecksWF).Returns("true");
        _moqEcsGateway.Setup(x => x.EcsWFCheck(It.IsAny<CheckProcessData>(), It.IsAny<string>())).ReturnsAsync(soapResponse);
        _moqAudit.Setup(x => x.AuditAdd(It.IsAny<AuditData>(), null)).ReturnsAsync("");

        // Act
        var (status, tier) = await _sut.ProcessCheckAsync(item.EligibilityCheckID);

        // Assert
        status.Should().Be(CheckEligibilityStatus.eligible);
        JsonConvert.DeserializeObject<CheckProcessData>(item.CheckData)?.LastName.Should().Be(requestLastName.ToUpper());
    }

    [Test]
    public async Task Given_validRequest_dobNonMatch_Process_Should_Return_updatedStatus_notFound()
    {
        // Arrange
        var item = _fixture.Create<EligibilityCheck>();
        var wf = _fixture.Create<CheckEligibilityRequestWorkingFamiliesData>();
        wf.DateOfBirth = "2022-01-01";
        wf.NationalInsuranceNumber = "AB123456C";
        wf.EligibilityCode = "50012345678";
        wf.LastName = "smith";
        var dataItem = GetCheckProcessData(wf);
        item.Type = CheckEligibilityType.WorkingFamilies;
        item.Status = CheckEligibilityStatus.queuedForProcessing;
        item.CheckData = JsonConvert.SerializeObject(dataItem);
        item.IsDeleted = false;
        _fakeInMemoryDb.CheckEligibilities.Add(item);

        var wfEvent = _fixture.Create<WorkingFamiliesEvent>();
        wfEvent.EligibilityCode = "50012345678";
        wfEvent.ParentNationalInsuranceNumber = "AB123456C";
        wfEvent.ParentLastName = "smith";
        wfEvent.ParentDateOfBirth = new DateTime(1980, 1, 1);
        wfEvent.ChildDateOfBirth = new DateTime(1980, 1, 1);
        wfEvent.ValidityEndDate = DateTime.Today.AddDays(-1);
        wfEvent.GracePeriodEndDate = DateTime.Today.AddDays(-1);
        _fakeInMemoryDb.WorkingFamiliesEvents.Add(wfEvent);
        await _fakeInMemoryDb.SaveChangesAsync();

        _moqEcsGateway.Setup(x => x.UseEcsforChecksWF).Returns("false");
        _moqAudit.Setup(x => x.AuditAdd(It.IsAny<AuditData>(), null)).ReturnsAsync("");
        // Act
        var (status, tier) = await _sut.ProcessCheckAsync(item.EligibilityCheckID);

        // Assert
        status.Should().Be(CheckEligibilityStatus.notFound);
    }

    [Test]
    public async Task ECS_Given_validRequest_lastNameNonMatch_Process_Should_Return_updatedStatus_eligible()
    {
        // Arrange
        var item = _fixture.Create<EligibilityCheck>();
        var wf = _fixture.Create<CheckEligibilityRequestWorkingFamiliesData>();
        wf.DateOfBirth = "2022-01-01";
        wf.NationalInsuranceNumber = "AB123456C";
        wf.EligibilityCode = "50012345678";
        wf.LastName = "smith";
        var dataItem = GetCheckProcessData(wf);
        item.Type = CheckEligibilityType.WorkingFamilies;
        item.Status = CheckEligibilityStatus.queuedForProcessing;
        item.IsDeleted = false;
        item.CheckData = JsonConvert.SerializeObject(dataItem);
        _fakeInMemoryDb.CheckEligibilities.Add(item);

        var wfEvent = _fixture.Create<WorkingFamiliesEvent>();
        wfEvent.EligibilityCode = "50012345678";
        wfEvent.ParentNationalInsuranceNumber = "AB123456C";
        wfEvent.ParentLastName = "doe";
        wfEvent.ParentDateOfBirth = new DateTime(1980, 1, 1);
        wfEvent.ChildDateOfBirth = new DateTime(2022, 1, 1);
        wfEvent.ValidityEndDate = DateTime.Today.AddDays(-1);
        wfEvent.ValidityStartDate = DateTime.Today.AddDays(-2);
        wfEvent.GracePeriodEndDate = DateTime.Today.AddDays(-1);
        _fakeInMemoryDb.WorkingFamiliesEvents.Add(wfEvent);
        await _fakeInMemoryDb.SaveChangesAsync();
        _moqAudit.Setup(x => x.AuditAdd(It.IsAny<AuditData>(), null)).ReturnsAsync("");
        _moqEcsGateway.Setup(x => x.UseEcsforChecksWF).Returns("true");
        var ecsSoapCheckResponse = new SoapCheckResponse { Status = "1", ErrorCode = "0", Qualifier = "", ValidityEndDate = DateTime.Today.AddDays(-1).ToString(), ValidityStartDate = DateTime.Today.AddDays(-2).ToString(), GracePeriodEndDate = DateTime.Today.AddDays(1).ToString() };
        _moqEcsGateway.Setup(x => x.EcsWFCheck(It.IsAny<CheckProcessData>(), It.IsAny<string>())).ReturnsAsync(ecsSoapCheckResponse);
        // Act
        var (status, tier) = await _sut.ProcessCheckAsync(item.EligibilityCheckID);

        // Assert
        status.Should().Be(CheckEligibilityStatus.eligible);
    }

    [Test]
    public async Task Given_SurnameMismatchAndNoPartner_Process_Should_Not_Return_NotFound()
    {
        var item = CreateWorkingFamiliesCheck("50012345678");
        var wfEvent = CreateWorkingFamiliesEvent(item);

        wfEvent.ChildFirstName = "Alex";
        wfEvent.ChildLastName = "Doe";
        wfEvent.ParentFirstName = "Sam";

        // Request surname is "smith"; the recorded parent is "DOE".
        wfEvent.ParentLastName = "DOE";
        wfEvent.PartnerLastName = null;
        wfEvent.PartnerNationalInsuranceNumber = null;

        _fakeInMemoryDb.CheckEligibilities.Add(item);
        _fakeInMemoryDb.WorkingFamiliesEvents.Add(wfEvent);

        await _fakeInMemoryDb.SaveChangesAsync();

        _moqEcsGateway
            .Setup(x => x.UseEcsforChecksWF)
            .Returns("false");

        _moqAudit
            .Setup(x => x.AuditAdd(It.IsAny<AuditData>(), null))
            .ReturnsAsync("");

        var (status, _) = await _sut.ProcessCheckAsync(
            item.EligibilityCheckID);

        status.Should().NotBe(
            CheckEligibilityStatus.notFound);
    }

    [TestCase("Parent")]
    [TestCase("Partner")]
    [TestCase("Child")]
    public async Task Given_ParentPartnerOrChildSurnameMatchesCaseInsensitively_Process_Should_Return_Eligible(
        string matchingSurnameField)
    {
        var item = CreateWorkingFamiliesCheck("50012345678");
        var wfEvent = CreateWorkingFamiliesEvent(item);

        wfEvent.ParentFirstName = "Alex";
        wfEvent.ChildFirstName = "Sam";
        wfEvent.ParentLastName = matchingSurnameField == "Parent" ? "SMITH" : "DOE";
        wfEvent.PartnerLastName = matchingSurnameField == "Partner" ? "SMITH" : "DOE";
        wfEvent.ChildLastName = matchingSurnameField == "Child" ? "SMITH" : "DOE";
        wfEvent.PartnerNationalInsuranceNumber = null;

        _fakeInMemoryDb.CheckEligibilities.Add(item);
        _fakeInMemoryDb.WorkingFamiliesEvents.Add(wfEvent);

        await _fakeInMemoryDb.SaveChangesAsync();

        _moqEcsGateway
            .Setup(x => x.UseEcsforChecksWF)
            .Returns("false");

        _moqAudit
            .Setup(x => x.AuditAdd(It.IsAny<AuditData>(), null))
            .ReturnsAsync("");

        var (status, _) = await _sut.ProcessCheckAsync(
            item.EligibilityCheckID);

        status.Should().Be(CheckEligibilityStatus.eligible);
    }

    [TestCase(1, CheckEligibilityStatus.eligible)]
    [TestCase(0, CheckEligibilityStatus.error)]
    [TestCase(null, CheckEligibilityStatus.error)]
    public async Task Given_TiedWorkingFamiliesSubmissionDates_Process_Should_UseCreationTime(
        int? minutesBetweenCreationTimes, CheckEligibilityStatus expectedStatus)
    {
        var check = CreateWorkingFamiliesCheck("50012345678");
        var earlierEvent = CreateWorkingFamiliesEvent(check);
        earlierEvent.ParentNationalInsuranceNumber = "CD123456A";
        earlierEvent.CreatedDateTime = minutesBetweenCreationTimes.HasValue ? earlierEvent.SubmissionDate : null;
        var laterEvent = CreateWorkingFamiliesEvent(check);
        laterEvent.CreatedDateTime = earlierEvent.CreatedDateTime?.AddMinutes(minutesBetweenCreationTimes.GetValueOrDefault());

        _fakeInMemoryDb.CheckEligibilities.Add(check);
        _fakeInMemoryDb.WorkingFamiliesEvents.AddRange(earlierEvent, laterEvent);
        await _fakeInMemoryDb.SaveChangesAsync();
        _moqEcsGateway.Setup(x => x.UseEcsforChecksWF).Returns("false");

        var (status, _) = await _sut.ProcessCheckAsync(check.EligibilityCheckID);

        status.Should().Be(expectedStatus);
        var savedCheck = await _fakeInMemoryDb.CheckEligibilities.FindAsync(check.EligibilityCheckID);
        savedCheck.Status.Should().Be(expectedStatus);
        if (expectedStatus == CheckEligibilityStatus.error)
        {
            JsonConvert.DeserializeObject<CheckProcessData>(savedCheck.CheckData).ValidityStartDate.Should().BeNull();
        }
    }

    [Test]
    public async Task Given_PreviousAmbiguityIsResolved_Process_Should_ReplaceTheErrorWithTheCheckResult()
    {
        var check = CreateWorkingFamiliesCheck("50012345678");
        check.Status = CheckEligibilityStatus.error;
        var activeEvent = CreateWorkingFamiliesEvent(check);
        _fakeInMemoryDb.CheckEligibilities.Add(check);
        _fakeInMemoryDb.WorkingFamiliesEvents.Add(activeEvent);
        await _fakeInMemoryDb.SaveChangesAsync();
        _moqEcsGateway.Setup(x => x.UseEcsforChecksWF).Returns("false");

        var (status, _) = await _sut.ProcessCheckAsync(check.EligibilityCheckID);

        status.Should().Be(CheckEligibilityStatus.eligible);
        var savedCheck = await _fakeInMemoryDb.CheckEligibilities.FindAsync(check.EligibilityCheckID);
        JsonConvert.DeserializeObject<CheckProcessData>(savedCheck.CheckData).ValidityStartDate
            .Should().Be(activeEvent.ValidityStartDate.ToString("yyyy-MM-dd"));
    }

    [Test]
    public async Task Given_SoftDeletedWorkingFamiliesEvents_Process_Should_IgnoreTheirIdentityAndDates()
    {
        var check = CreateWorkingFamiliesCheck("50012345678");
        var activeEvent = CreateWorkingFamiliesEvent(check);
        var deletedLatest = CreateWorkingFamiliesEvent(check, validityStartDate: DateTime.Today);
        deletedLatest.ParentNationalInsuranceNumber = "CD123456A";
        deletedLatest.IsDeleted = true;
        var deletedHistory = CreateWorkingFamiliesEvent(check, validityStartDate: DateTime.Today.AddDays(-10));
        deletedHistory.IsDeleted = true;

        _fakeInMemoryDb.CheckEligibilities.Add(check);
        _fakeInMemoryDb.WorkingFamiliesEvents.AddRange(deletedLatest, activeEvent, deletedHistory);
        await _fakeInMemoryDb.SaveChangesAsync();
        _moqEcsGateway.Setup(x => x.UseEcsforChecksWF).Returns("false");

        var (status, _) = await _sut.ProcessCheckAsync(check.EligibilityCheckID);

        status.Should().Be(CheckEligibilityStatus.eligible);
        var savedCheck = await _fakeInMemoryDb.CheckEligibilities.FindAsync(check.EligibilityCheckID);
        JsonConvert.DeserializeObject<CheckProcessData>(savedCheck.CheckData).ValidityStartDate
            .Should().Be(activeEvent.ValidityStartDate.ToString("yyyy-MM-dd"));
    }

    [Test]
    public async Task Given_Contiguous_WF_Events_Request_Should_Return_Earliest_VSD_single_event()
    {
        // Arrange
        var item = _fixture.Create<EligibilityCheck>();
        var wf = _fixture.Create<CheckEligibilityRequestWorkingFamiliesData>();
        wf.DateOfBirth = "2022-01-01";
        wf.NationalInsuranceNumber = "AB123456C";
        wf.EligibilityCode = "50012345678";
        wf.LastName = "smith";
        var dataItem = GetCheckProcessData(wf);
        item.Type = CheckEligibilityType.WorkingFamilies;
        item.Status = CheckEligibilityStatus.queuedForProcessing;
        item.CheckData = JsonConvert.SerializeObject(dataItem);
        _fakeInMemoryDb.CheckEligibilities.Add(item);

        var wfEvent = _fixture.Create<WorkingFamiliesEvent>();
        wfEvent.EligibilityCode = "50012345678";
        wfEvent.ParentNationalInsuranceNumber = "AB123456C";
        wfEvent.ParentLastName = "smith";
        wfEvent.ParentDateOfBirth = new DateTime(1980, 1, 1);
        wfEvent.ChildDateOfBirth = new DateTime(2022, 1, 1);
        wfEvent.ValidityEndDate = DateTime.Today.AddDays(1);
        wfEvent.GracePeriodEndDate = DateTime.Today.AddDays(1);
        wfEvent.ValidityStartDate = DateTime.Today.AddDays(-1);
        wfEvent.DiscretionaryValidityStartDate = DateTime.Today.AddDays(-1);
        _fakeInMemoryDb.WorkingFamiliesEvents.Add(wfEvent);
        await _fakeInMemoryDb.SaveChangesAsync();
        _moqAudit.Setup(x => x.AuditAdd(It.IsAny<AuditData>(), null)).ReturnsAsync("");
        _moqEcsGateway.Setup(x => x.UseEcsforChecksWF).Returns("false");

        // Act
        var (status, tier) = await _sut.ProcessCheckAsync(item.EligibilityCheckID);

        // Assert
        status.Should().Be(CheckEligibilityStatus.eligible);
        var result = _fakeInMemoryDb.CheckEligibilities.FirstOrDefault(x => x.EligibilityCheckID == item.EligibilityCheckID);
        var checkData = JsonConvert.DeserializeObject<CheckProcessData>(result.CheckData);
        checkData.ValidityStartDate.Should().Be(wfEvent.DiscretionaryValidityStartDate.ToString("yyyy-MM-dd"));
        checkData.GracePeriodEndDate.Should().Be(wfEvent.GracePeriodEndDate.ToString("yyyy-MM-dd"));
    }

    [Test]
    public async Task Given_Contiguous_WF_Events_Request_Should_Return_Earliest_VSD_reconfirmed_event()
    {
        // Arrange
        var item = _fixture.Create<EligibilityCheck>();
        var wf = _fixture.Create<CheckEligibilityRequestWorkingFamiliesData>();
        wf.DateOfBirth = "2022-01-01";
        wf.NationalInsuranceNumber = "AB123456C";
        wf.EligibilityCode = "50012345678";
        wf.LastName = "smith";
        var dataItem = GetCheckProcessData(wf);
        item.Type = CheckEligibilityType.WorkingFamilies;
        item.Status = CheckEligibilityStatus.queuedForProcessing;
        item.CheckData = JsonConvert.SerializeObject(dataItem);
        _fakeInMemoryDb.CheckEligibilities.Add(item);

        var wfEvent = _fixture.Create<WorkingFamiliesEvent>();
        wfEvent.EligibilityCode = "50012345678";
        wfEvent.ParentNationalInsuranceNumber = "AB123456C";
        wfEvent.ParentLastName = "smith";
        wfEvent.ParentDateOfBirth = new DateTime(1980, 1, 1);
        wfEvent.ChildDateOfBirth = new DateTime(2022, 1, 1);
        wfEvent.ValidityEndDate = DateTime.Today.AddDays(-10);
        wfEvent.GracePeriodEndDate = DateTime.Today.AddDays(-10);
        wfEvent.SubmissionDate = DateTime.Today.AddDays(-20);
        wfEvent.ValidityStartDate = DateTime.Today.AddDays(-20);
        wfEvent.DiscretionaryValidityStartDate = DateTime.Today.AddDays(-20);
        _fakeInMemoryDb.WorkingFamiliesEvents.Add(wfEvent);

        var reconfirmedEvent = _fixture.Create<WorkingFamiliesEvent>();
        reconfirmedEvent.EligibilityCode = "50012345678";
        reconfirmedEvent.ParentNationalInsuranceNumber = "AB123456C";
        reconfirmedEvent.ParentLastName = "smith";
        reconfirmedEvent.ParentDateOfBirth = new DateTime(1980, 1, 1);
        reconfirmedEvent.ChildDateOfBirth = new DateTime(2022, 1, 1);
        reconfirmedEvent.ValidityEndDate = DateTime.Today.AddDays(10);
        reconfirmedEvent.GracePeriodEndDate = DateTime.Today.AddDays(10);
        reconfirmedEvent.SubmissionDate = DateTime.Today.AddDays(-10);
        reconfirmedEvent.ValidityStartDate = DateTime.Today.AddDays(-10);
        reconfirmedEvent.DiscretionaryValidityStartDate = DateTime.Today.AddDays(-10);
        _fakeInMemoryDb.WorkingFamiliesEvents.Add(reconfirmedEvent);
        await _fakeInMemoryDb.SaveChangesAsync();
        _moqAudit.Setup(x => x.AuditAdd(It.IsAny<AuditData>(), null)).ReturnsAsync("");
        _moqEcsGateway.Setup(x => x.UseEcsforChecksWF).Returns("false");

        // Act
        var (status, tier) = await _sut.ProcessCheckAsync(item.EligibilityCheckID);

        // Assert
        status.Should().Be(CheckEligibilityStatus.eligible);
        var result = _fakeInMemoryDb.CheckEligibilities.FirstOrDefault(x => x.EligibilityCheckID == item.EligibilityCheckID);
        var checkData = JsonConvert.DeserializeObject<CheckProcessData>(result.CheckData);
        checkData.ValidityStartDate.Should().Be(wfEvent.DiscretionaryValidityStartDate.ToString("yyyy-MM-dd"));
        checkData.GracePeriodEndDate.Should().Be(reconfirmedEvent.GracePeriodEndDate.ToString("yyyy-MM-dd"));
    }

    [Test]
    public async Task Given_NonContiguous_WF_Events_Request_Should_Return_Earliest_VSD_In_Block()
    {
        // Arrange
        var item = _fixture.Create<EligibilityCheck>();
        var wf = _fixture.Create<CheckEligibilityRequestWorkingFamiliesData>();
        wf.DateOfBirth = "2022-01-01";
        wf.NationalInsuranceNumber = "AB123456C";
        wf.EligibilityCode = "50012345678";
        wf.LastName = "smith";
        var dataItem = GetCheckProcessData(wf);
        item.Type = CheckEligibilityType.WorkingFamilies;
        item.Status = CheckEligibilityStatus.queuedForProcessing;
        item.CheckData = JsonConvert.SerializeObject(dataItem);
        item.IsDeleted = false;
        _fakeInMemoryDb.CheckEligibilities.Add(item);

        var wfEvent = _fixture.Create<WorkingFamiliesEvent>();
        wfEvent.EligibilityCode = "50012345678";
        wfEvent.ParentNationalInsuranceNumber = "AB123456C";
        wfEvent.ParentLastName = "smith";
        wfEvent.ParentDateOfBirth = new DateTime(1980, 1, 1);
        wfEvent.ChildDateOfBirth = new DateTime(2022, 1, 1);
        wfEvent.ValidityEndDate = DateTime.Today.AddDays(-15);
        wfEvent.GracePeriodEndDate = DateTime.Today.AddDays(-15);
        wfEvent.SubmissionDate = DateTime.Today.AddDays(-20);
        wfEvent.ValidityStartDate = DateTime.Today.AddDays(-20);
        wfEvent.DiscretionaryValidityStartDate = DateTime.Today.AddDays(-20);
        _fakeInMemoryDb.WorkingFamiliesEvents.Add(wfEvent);

        var reconfirmedEvent = _fixture.Create<WorkingFamiliesEvent>();
        reconfirmedEvent.EligibilityCode = "50012345678";
        reconfirmedEvent.ParentNationalInsuranceNumber = "AB123456C";
        reconfirmedEvent.ParentLastName = "smith";
        reconfirmedEvent.ParentDateOfBirth = new DateTime(1980, 1, 1);
        reconfirmedEvent.ChildDateOfBirth = new DateTime(2022, 1, 1);
        reconfirmedEvent.ValidityEndDate = DateTime.Today.AddDays(10);
        reconfirmedEvent.GracePeriodEndDate = DateTime.Today.AddDays(10);
        reconfirmedEvent.SubmissionDate = DateTime.Today.AddDays(-10);
        reconfirmedEvent.ValidityStartDate = DateTime.Today.AddDays(-10);
        reconfirmedEvent.DiscretionaryValidityStartDate = DateTime.Today.AddDays(-10);
        _fakeInMemoryDb.WorkingFamiliesEvents.Add(reconfirmedEvent);
        await _fakeInMemoryDb.SaveChangesAsync();
        _moqAudit.Setup(x => x.AuditAdd(It.IsAny<AuditData>(), null)).ReturnsAsync("");
        _moqEcsGateway.Setup(x => x.UseEcsforChecksWF).Returns("false");

        // Act
        var (status, tier) = await _sut.ProcessCheckAsync(item.EligibilityCheckID);

        // Assert
        status.Should().Be(CheckEligibilityStatus.eligible);
        var result = _fakeInMemoryDb.CheckEligibilities.FirstOrDefault(x => x.EligibilityCheckID == item.EligibilityCheckID);
        var checkData = JsonConvert.DeserializeObject<CheckProcessData>(result.CheckData);
        checkData.ValidityStartDate.Should().Be(reconfirmedEvent.DiscretionaryValidityStartDate.ToString("yyyy-MM-dd"));
        checkData.GracePeriodEndDate.Should().Be(reconfirmedEvent.GracePeriodEndDate.ToString("yyyy-MM-dd"));
    }

    [Test]
    public async Task Given_NonContiguous_WF_Events_Blocks_Request_Should_Return_Earliest_VSD_In_Current_Block()
    {
        // Arrange
        var item = _fixture.Create<EligibilityCheck>();
        var wf = _fixture.Create<CheckEligibilityRequestWorkingFamiliesData>();
        wf.DateOfBirth = "2022-01-01";
        wf.NationalInsuranceNumber = "AB123456C";
        wf.EligibilityCode = "50012345678";
        wf.LastName = "smith";
        var dataItem = GetCheckProcessData(wf);
        item.Type = CheckEligibilityType.WorkingFamilies;
        item.Status = CheckEligibilityStatus.queuedForProcessing;
        item.CheckData = JsonConvert.SerializeObject(dataItem);
        item.IsDeleted = false;
        _fakeInMemoryDb.CheckEligibilities.Add(item);

        //Active block
        var wfEvent = _fixture.Create<WorkingFamiliesEvent>();
        wfEvent.EligibilityCode = "50012345678";
        wfEvent.ParentNationalInsuranceNumber = "AB123456C";
        wfEvent.ParentLastName = "smith";
        wfEvent.ParentDateOfBirth = new DateTime(1980, 1, 1);
        wfEvent.ChildDateOfBirth = new DateTime(2022, 1, 1);
        wfEvent.ValidityEndDate = DateTime.Today.AddDays(-10);
        wfEvent.GracePeriodEndDate = DateTime.Today.AddDays(-10);
        wfEvent.SubmissionDate = DateTime.Today.AddDays(-20);
        wfEvent.ValidityStartDate = DateTime.Today.AddDays(-20);
        wfEvent.DiscretionaryValidityStartDate = DateTime.Today.AddDays(-20);
        _fakeInMemoryDb.WorkingFamiliesEvents.Add(wfEvent);

        var reconfirmedEvent = _fixture.Create<WorkingFamiliesEvent>();
        reconfirmedEvent.EligibilityCode = "50012345678";
        reconfirmedEvent.ParentNationalInsuranceNumber = "AB123456C";
        reconfirmedEvent.ParentLastName = "smith";
        reconfirmedEvent.ParentDateOfBirth = new DateTime(1980, 1, 1);
        reconfirmedEvent.ChildDateOfBirth = new DateTime(2022, 1, 1);
        reconfirmedEvent.ValidityEndDate = DateTime.Today.AddDays(10);
        reconfirmedEvent.GracePeriodEndDate = DateTime.Today.AddDays(10);
        reconfirmedEvent.SubmissionDate = DateTime.Today.AddDays(-10);
        reconfirmedEvent.ValidityStartDate = DateTime.Today.AddDays(-10);
        reconfirmedEvent.DiscretionaryValidityStartDate = DateTime.Today.AddDays(-10);
        _fakeInMemoryDb.WorkingFamiliesEvents.Add(reconfirmedEvent);

        //Previous block
        var prevWfEvent = _fixture.Create<WorkingFamiliesEvent>();
        prevWfEvent.EligibilityCode = "50012345678";
        prevWfEvent.ParentNationalInsuranceNumber = "AB123456C";
        prevWfEvent.ParentLastName = "smith";
        prevWfEvent.ParentDateOfBirth = new DateTime(1980, 1, 1);
        prevWfEvent.ChildDateOfBirth = new DateTime(2022, 1, 1);
        prevWfEvent.ValidityEndDate = DateTime.Today.AddDays(-35);
        prevWfEvent.GracePeriodEndDate = DateTime.Today.AddDays(-35);
        prevWfEvent.SubmissionDate = DateTime.Today.AddDays(-45);
        prevWfEvent.ValidityStartDate = DateTime.Today.AddDays(-45);
        prevWfEvent.DiscretionaryValidityStartDate = DateTime.Today.AddDays(-45);
        _fakeInMemoryDb.WorkingFamiliesEvents.Add(prevWfEvent);

        var prevReconfirmedEvent = _fixture.Create<WorkingFamiliesEvent>();
        prevReconfirmedEvent.EligibilityCode = "50012345678";
        prevReconfirmedEvent.ParentNationalInsuranceNumber = "AB123456C";
        prevReconfirmedEvent.ParentLastName = "smith";
        prevReconfirmedEvent.ParentDateOfBirth = new DateTime(1980, 1, 1);
        prevReconfirmedEvent.ChildDateOfBirth = new DateTime(2022, 1, 1);
        prevReconfirmedEvent.ValidityEndDate = DateTime.Today.AddDays(-25);
        prevReconfirmedEvent.GracePeriodEndDate = DateTime.Today.AddDays(-25);
        prevReconfirmedEvent.SubmissionDate = DateTime.Today.AddDays(-35);
        prevReconfirmedEvent.ValidityStartDate = DateTime.Today.AddDays(-35);
        prevReconfirmedEvent.DiscretionaryValidityStartDate = DateTime.Today.AddDays(-35);
        _fakeInMemoryDb.WorkingFamiliesEvents.Add(prevReconfirmedEvent);

        await _fakeInMemoryDb.SaveChangesAsync();
        _moqAudit.Setup(x => x.AuditAdd(It.IsAny<AuditData>(), null)).ReturnsAsync("");
        _moqEcsGateway.Setup(x => x.UseEcsforChecksWF).Returns("false");

        // Act
        var (status, tier) = await _sut.ProcessCheckAsync(item.EligibilityCheckID);

        // Assert
        status.Should().Be(CheckEligibilityStatus.eligible);
        var result = _fakeInMemoryDb.CheckEligibilities.FirstOrDefault(x => x.EligibilityCheckID == item.EligibilityCheckID);
        var checkData = JsonConvert.DeserializeObject<CheckProcessData>(result.CheckData);
        checkData.ValidityStartDate.Should().Be(wfEvent.DiscretionaryValidityStartDate.ToString("yyyy-MM-dd"));
        checkData.GracePeriodEndDate.Should().Be(reconfirmedEvent.GracePeriodEndDate.ToString("yyyy-MM-dd"));
    }

    [Test]
    public async Task Given_ECE_Failed_Making_Request_To_CAPI_Should_Return_Error()
    {
        //Arrange

        var eligibilityPolicy = _fixture.Build<EligibilityPolicy>()
    .With(x => x.ID, 1)
    .With(x => x.CheckType, CheckEligibilityType.FreeSchoolMeals)
    .With(x => x.EligibilityCriteria, EligibilityCriteria.standard)
    .With(x => x.UniversalCreditThreshold, 61667)
    .Create();

        CheckProcessData checkProcessData = _fixture.Create<CheckProcessData>();
        CAPICitizenResponse citizenResponse = _fixture.Create<CAPICitizenResponse>();
        citizenResponse.Guid = string.Empty;
        citizenResponse.CheckEligibilityStatus = CheckEligibilityStatus.error;
        citizenResponse.ResponseCode = 0;
        citizenResponse.CAPIEndpoint = "/v2/citizens/match";
        citizenResponse.Reason = "ECE failed making a requet to GET citizen.";
        string correlationId = Guid.NewGuid().ToString();

        _moqDwpGateway.Setup(x => x.GetCitizen(It.IsAny<CitizenMatchRequest>(), It.IsAny<CheckEligibilityType>(), It.IsAny<string>()))
            .ReturnsAsync(citizenResponse);
        // Act
        CAPIClaimResponseBase response = await _sut.DwpCitizenCheck(checkProcessData, CheckEligibilityStatus.parentNotFound, correlationId, eligibilityPolicy);
        // Assert
        response.CAPIEndpoint.Should().BeEquivalentTo(citizenResponse.CAPIEndpoint);
        response.CheckEligibilityStatus.Should().Be(CheckEligibilityStatus.error);
        response.Reason.Should().Contain(citizenResponse.Reason);
        response.ResponseCode.Should().Be(citizenResponse.ResponseCode);
    }

    [Test]
    public async Task Given_Citizen_Request_Failed_Should_Return_Error()
    {
        CheckProcessData checkProcessData = _fixture.Create<CheckProcessData>();
        CAPICitizenResponse citizenResponse = _fixture.Create<CAPICitizenResponse>();
        citizenResponse.Guid = string.Empty;
        citizenResponse.CheckEligibilityStatus = CheckEligibilityStatus.error;
        citizenResponse.ResponseCode = HttpStatusCode.InternalServerError;
        citizenResponse.CAPIEndpoint = "/v2/citizens/match";
        citizenResponse.Reason = "CAPI failed getting citizen.";
        string correlationId = Guid.NewGuid().ToString();

        var eligibilityPolicy = _fixture.Build<EligibilityPolicy>()
    .With(x => x.ID, 1)
    .With(x => x.CheckType, CheckEligibilityType.FreeSchoolMeals)
    .With(x => x.EligibilityCriteria, EligibilityCriteria.standard)
    .With(x => x.UniversalCreditThreshold, 61667)
    .Create();
        // Arrange
        _moqDwpGateway.Setup(x => x.GetCitizen(It.IsAny<CitizenMatchRequest>(), It.IsAny<CheckEligibilityType>(), It.IsAny<string>()))
            .ReturnsAsync(citizenResponse);
        // Act
        CAPIClaimResponseBase response = await _sut.DwpCitizenCheck(checkProcessData, CheckEligibilityStatus.parentNotFound, correlationId, eligibilityPolicy);
        // Assert
        response.CAPIEndpoint.Should().BeEquivalentTo(citizenResponse.CAPIEndpoint);
        response.CheckEligibilityStatus.Should().Be(CheckEligibilityStatus.error);
        response.Reason.Should().Contain(citizenResponse.Reason);
        response.ResponseCode.Should().Be(citizenResponse.ResponseCode);
    }

    [Test]
    public async Task Given_Citizen_Has_Possible_Conflict_Should_Return_Error()
    {
        CheckProcessData checkProcessData = _fixture.Create<CheckProcessData>();
        CAPICitizenResponse citizenResponse = _fixture.Create<CAPICitizenResponse>();
        citizenResponse.Guid = string.Empty;
        citizenResponse.CheckEligibilityStatus = CheckEligibilityStatus.error;
        citizenResponse.ResponseCode = HttpStatusCode.UnprocessableEntity;
        citizenResponse.CAPIEndpoint = "/v2/citizens/match";
        citizenResponse.Reason = "Possible conflict";
        string correlationId = Guid.NewGuid().ToString();
        var eligibilityPolicy = _fixture.Build<EligibilityPolicy>()
    .With(x => x.ID, 1)
    .With(x => x.CheckType, CheckEligibilityType.FreeSchoolMeals)
    .With(x => x.EligibilityCriteria, EligibilityCriteria.standard)
    .With(x => x.UniversalCreditThreshold, 61667)
    .Create();
        // Arrange
        _moqDwpGateway.Setup(x => x.GetCitizen(It.IsAny<CitizenMatchRequest>(), It.IsAny<CheckEligibilityType>(), It.IsAny<string>()))
            .ReturnsAsync(citizenResponse);
        // Act
        CAPIClaimResponseBase response = await _sut.DwpCitizenCheck(checkProcessData, CheckEligibilityStatus.parentNotFound, correlationId, eligibilityPolicy);
        // Assert
        response.CAPIEndpoint.Should().BeEquivalentTo(citizenResponse.CAPIEndpoint);
        response.CheckEligibilityStatus.Should().Be(CheckEligibilityStatus.error);
        response.Reason.Should().Contain(citizenResponse.Reason);
        response.ResponseCode.Should().Be(citizenResponse.ResponseCode);
    }

    [Test]
    public async Task Given_Citizen_Is_Not_Found_Should_Return_ParentNotFound()
    {
        CheckProcessData checkProcessData = _fixture.Create<CheckProcessData>();
        CAPICitizenResponse citizenResponse = _fixture.Create<CAPICitizenResponse>();
        citizenResponse.Guid = string.Empty;
        citizenResponse.CheckEligibilityStatus = CheckEligibilityStatus.parentNotFound;
        citizenResponse.ResponseCode = HttpStatusCode.NotFound;
        citizenResponse.CAPIEndpoint = "/v2/citizens/match";
        citizenResponse.Reason = "No citizen found";
        string correlationId = Guid.NewGuid().ToString();

        var eligibilityPolicy = _fixture.Build<EligibilityPolicy>()
    .With(x => x.ID, 1)
    .With(x => x.CheckType, CheckEligibilityType.FreeSchoolMeals)
    .With(x => x.EligibilityCriteria, EligibilityCriteria.standard)
    .With(x => x.UniversalCreditThreshold, 61667)
    .Create();

        // Arrange
        _moqDwpGateway.Setup(x => x.GetCitizen(It.IsAny<CitizenMatchRequest>(), It.IsAny<CheckEligibilityType>(), It.IsAny<string>()))
            .ReturnsAsync(citizenResponse);
        // Act
        CAPIClaimResponseBase response = await _sut.DwpCitizenCheck(checkProcessData, CheckEligibilityStatus.parentNotFound, correlationId, eligibilityPolicy);
        // Assert
        response.CAPIEndpoint.Should().BeEquivalentTo(citizenResponse.CAPIEndpoint);
        response.CheckEligibilityStatus.Should().Be(CheckEligibilityStatus.parentNotFound);
        response.Reason.Should().Contain(citizenResponse.Reason);
        response.ResponseCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task Given_Citizen_Is_Found_Claim_Request_Attempt_Fails_Should_Return_Error()
    {
        // Arrange
        var eligibilityPolicy = _fixture.Build<EligibilityPolicy>()
        .With(x => x.ID, 1)
        .With(x => x.CheckType, CheckEligibilityType.FreeSchoolMeals)
        .With(x => x.EligibilityCriteria, EligibilityCriteria.standard)
        .With(x => x.UniversalCreditThreshold, 61667)
        .Create();

        CheckProcessData checkProcessData = _fixture.Create<CheckProcessData>();
        CAPICitizenResponse citizenResponse = _fixture.Create<CAPICitizenResponse>();
        string correlationId = Guid.NewGuid().ToString();

        var capiClaimResponse = _fixture.Build<CAPIClaimResponseBase>()
       .With(x => x.ResponseCode, HttpStatusCode.InternalServerError)
       .With(x => x.Reason, "ECE failed to POST to CAPI")
       .With(x => x.CAPIEndpoint, $"v2/citizens/{citizenResponse.Guid}/claims?benefitType=pensions_credit,universal_credit,employment_support_allowance_income_based,income_support,job_seekers_allowance_income_based")
       .Create();

        _moqDwpGateway.Setup(x => x.GetCitizen(It.IsAny<CitizenMatchRequest>(), It.IsAny<CheckEligibilityType>(), It.IsAny<string>()))
            .ReturnsAsync(citizenResponse);
        _moqDwpGateway.Setup(x => x.GetCitizenClaims(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<CheckEligibilityType>(), It.IsAny<string>(), It.IsAny<EligibilityPolicy>()))
            .ReturnsAsync(capiClaimResponse);

        // Act
        CAPIClaimResponseBase response = await _sut.DwpCitizenCheck(checkProcessData, CheckEligibilityStatus.parentNotFound, correlationId, eligibilityPolicy);

        // Assert
        response.CAPIEndpoint.Should().BeEquivalentTo($"v2/citizens/{citizenResponse.Guid}/claims?benefitType=pensions_credit,universal_credit,employment_support_allowance_income_based,income_support,job_seekers_allowance_income_based");
        response.CheckEligibilityStatus.Should().Be(CheckEligibilityStatus.error);
        response.Reason.Should().Contain("ECE failed to POST to CAPI");
        response.ResponseCode.Should().Be(HttpStatusCode.InternalServerError);
    }

    [Test]
    public async Task Given_Citizen_Is_Found_Claim_Returns_Server_Error_Should_Return_Error()
    {
        // Arrange
        var eligibilityPolicy = _fixture.Build<EligibilityPolicy>()
        .With(x => x.ID, 1)
        .With(x => x.CheckType, CheckEligibilityType.FreeSchoolMeals)
        .With(x => x.EligibilityCriteria, EligibilityCriteria.standard)
        .With(x => x.UniversalCreditThreshold, 61667)
        .Create();

        CheckProcessData checkProcessData = _fixture.Create<CheckProcessData>();
        CAPICitizenResponse citizenResponse = _fixture.Create<CAPICitizenResponse>();
        string correlationId = Guid.NewGuid().ToString();

        var capiClaimResponse = _fixture.Build<CAPIClaimResponseBase>()
       .With(x => x.CAPIEndpoint, $"v2/citizens/{citizenResponse.Guid}/claims?benefitType=pensions_credit,universal_credit,employment_support_allowance_income_based,income_support,job_seekers_allowance_income_based")
       .With(x => x.ResponseCode, HttpStatusCode.InternalServerError)
       .With(x => x.Reason, "Get CAPI citizen claim failed")
       .Create();

        // Arrange
        _moqDwpGateway.Setup(x => x.GetCitizen(It.IsAny<CitizenMatchRequest>(), It.IsAny<CheckEligibilityType>(), It.IsAny<string>()))
            .ReturnsAsync(citizenResponse);
        _moqDwpGateway.Setup(x => x.GetCitizenClaims(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<CheckEligibilityType>(), It.IsAny<string>(), It.IsAny<EligibilityPolicy>()))
            .ReturnsAsync((capiClaimResponse));
        // Act
        CAPIClaimResponseBase response = await _sut.DwpCitizenCheck(checkProcessData, CheckEligibilityStatus.parentNotFound, correlationId, null);

        // Assert
        response.CAPIEndpoint.Should().BeEquivalentTo($"v2/citizens/{citizenResponse.Guid}/claims?benefitType=pensions_credit,universal_credit,employment_support_allowance_income_based,income_support,job_seekers_allowance_income_based");
        response.CheckEligibilityStatus.Should().Be(CheckEligibilityStatus.error);
        response.Reason.Should().Contain("Get CAPI citizen claim failed");
        response.ResponseCode.Should().Be(HttpStatusCode.InternalServerError);
    }

    [Test]
    public async Task Given_Citizen_Is_Found_Claim_Returns_200_Check_Benefit_Logic_Entitlemment_Is_False_Should_Return_Not_Eligible()
    {
        // Arrange
        string correlationId = Guid.NewGuid().ToString();
        CAPICitizenResponse citizenResponse = _fixture.Create<CAPICitizenResponse>();
        var capiClaimResponse = _fixture.Build<CAPIClaimResponseBase>()

        .With(x => x.ResponseCode, HttpStatusCode.NotFound)
        .With(x => x.CAPIEndpoint, $"v2/citizens/{citizenResponse.Guid}/claims?benefitType=pensions_credit,universal_credit,employment_support_allowance_income_based,income_support,job_seekers_allowance_income_based")
        .With(x => x.Reason, "CAPI returned status 200, but no benefits found after using business logic")
        .Create();

        var eligibilityPolicy = _fixture.Build<EligibilityPolicy>()
        .With(x => x.ID, 1)
        .With(x => x.CheckType, CheckEligibilityType.FreeSchoolMeals)
        .With(x => x.EligibilityCriteria, EligibilityCriteria.standard)
        .With(x => x.UniversalCreditThreshold, 61667)
        .Create();

        CheckProcessData checkProcessData = _fixture.Create<CheckProcessData>();

        // Arrange
        _moqDwpGateway.Setup(x => x.GetCitizen(It.IsAny<CitizenMatchRequest>(), It.IsAny<CheckEligibilityType>(), It.IsAny<string>()))
            .ReturnsAsync(citizenResponse);
        _moqDwpGateway.Setup(x => x.GetCitizenClaims(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<CheckEligibilityType>(), It.IsAny<string>(), It.IsAny<EligibilityPolicy>()))
            .ReturnsAsync(capiClaimResponse);

        // Act
        CAPIClaimResponseBase response = await _sut.DwpCitizenCheck(checkProcessData, CheckEligibilityStatus.parentNotFound, correlationId, eligibilityPolicy);

        // Assert
        response.CAPIEndpoint.Should().BeEquivalentTo($"v2/citizens/{citizenResponse.Guid}/claims?benefitType=pensions_credit,universal_credit,employment_support_allowance_income_based,income_support,job_seekers_allowance_income_based");
        response.CheckEligibilityStatus.Should().Be(CheckEligibilityStatus.notEligible);
        response.Reason.Should().Be("CAPI returned status 200, but no benefits found after using business logic");
        response.ResponseCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task Given_Citizen_Is_Found_Claim_Is_Not_Found_Should_Return_Not_Eligible()
    {
        // Arrange
        CheckProcessData checkProcessData = _fixture.Create<CheckProcessData>();
        CAPICitizenResponse citizenResponse = _fixture.Create<CAPICitizenResponse>();
        string correlationId = Guid.NewGuid().ToString();
        string reason = "CAPI did not find any data for this citizen";

        var capiClaimResponse = _fixture.Build<CAPIClaimResponseBase>()
        .With(x => x.ResponseCode, HttpStatusCode.NotFound)
        .With(x => x.CAPIEndpoint, $"v2/citizens/{citizenResponse.Guid}/claims?benefitType=pensions_credit,universal_credit,employment_support_allowance_income_based,income_support,job_seekers_allowance_income_based")
        .With(x => x.Reason, reason)
        .Create();

        var eligibilityPolicy = _fixture.Build<EligibilityPolicy>()
        .With(x => x.ID, 1)
        .With(x => x.CheckType, CheckEligibilityType.FreeSchoolMeals)
        .With(x => x.EligibilityCriteria, EligibilityCriteria.standard)
        .With(x => x.UniversalCreditThreshold, 61667)
        .Create();

        _moqDwpGateway.Setup(x => x.GetCitizen(It.IsAny<CitizenMatchRequest>(), It.IsAny<CheckEligibilityType>(), It.IsAny<string>()))
            .ReturnsAsync(citizenResponse);
        _moqDwpGateway.Setup(x => x.GetCitizenClaims(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
               It.IsAny<CheckEligibilityType>(), It.IsAny<string>(), It.IsAny<EligibilityPolicy>()))
            .ReturnsAsync((capiClaimResponse));
        // Act
        CAPIClaimResponseBase response = await _sut.DwpCitizenCheck(checkProcessData, CheckEligibilityStatus.parentNotFound, correlationId, eligibilityPolicy);

        // Assert
        response.CAPIEndpoint.Should().BeEquivalentTo($"v2/citizens/{citizenResponse.Guid}/claims?benefitType=pensions_credit,universal_credit,employment_support_allowance_income_based,income_support,job_seekers_allowance_income_based");
        response.CheckEligibilityStatus.Should().Be(CheckEligibilityStatus.notEligible);
        response.Reason.Should().Be(reason);
        response.ResponseCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task Given_Citizen_Is_Found_Claim_Is_Found_Result_Should_Return_Eligible_Standard()
    {
        // Arrange
        CheckProcessData checkProcessData = _fixture.Build<CheckProcessData>()
            .With(x => x.Type, CheckEligibilityType.FreeSchoolMeals)
            .With(x => x.NationalInsuranceNumber, "AB123456C")
            .Create();
        CAPICitizenResponse citizenResponse = _fixture.Create<CAPICitizenResponse>();
        string correlationId = Guid.NewGuid().ToString();
        string reason =
            "CAPI confirms citizen has benefit of type -" +
            "employment_support_allowance_income_based" +
            "or income_support, " +
            "or job_seekers_allowance_income_based, " +
            "or pensions_credit " +
            "or universal_credit ";

        var capiClaimResponse = _fixture.Build<CAPIClaimResponseBase>()
        .With(x => x.ResponseCode, HttpStatusCode.OK)
        .With(x => x.CAPIEndpoint, $"v2/citizens/{citizenResponse.Guid}/claims?benefitType=pensions_credit,universal_credit,employment_support_allowance_income_based,income_support,job_seekers_allowance_income_based")
        .With(x => x.Reason, reason)
        .Create();

        var eligibilityPolicy = _fixture.Build<EligibilityPolicy>()
        .With(x => x.ID, 1)
        .With(x => x.CheckType, CheckEligibilityType.FreeSchoolMeals)
        .With(x => x.EligibilityCriteria, EligibilityCriteria.standard)
        .With(x => x.UniversalCreditThreshold, 61667)
        .Create();
        _moqDwpGateway.Setup(x => x.GetCitizen(It.IsAny<CitizenMatchRequest>(), It.IsAny<CheckEligibilityType>(), It.IsAny<string>()))
            .ReturnsAsync(citizenResponse);
        _moqDwpGateway.Setup(x => x.GetCitizenClaims(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<CheckEligibilityType>(), It.IsAny<string>(), eligibilityPolicy))
            .ReturnsAsync(capiClaimResponse);
        // Act
        CAPIClaimResponseBase response = await _sut.DwpCitizenCheck(checkProcessData, CheckEligibilityStatus.parentNotFound, correlationId, eligibilityPolicy);

        // Assert
        response.CAPIEndpoint.Should().BeEquivalentTo($"v2/citizens/{citizenResponse.Guid}/claims?benefitType=pensions_credit,universal_credit,employment_support_allowance_income_based,income_support,job_seekers_allowance_income_based");
        response.CheckEligibilityStatus.Should().Be(CheckEligibilityStatus.eligible);
        response.Reason.Should().Be(reason);
        response.ResponseCode.Should().Be(HttpStatusCode.OK);
    }

    [Test]
    public async Task ProcessCheckAsync_StandardCheck_PreservesReferenceWhenRewritingCheckData(
        [Values(CheckEligibilityType.FreeSchoolMeals, CheckEligibilityType.TwoYearOffer,
            CheckEligibilityType.EarlyYearPupilPremium)] CheckEligibilityType type,
        [Values(null, "", "  Current  reference  ")] string? reference)
    {
        var request = new CheckEligibilityRequestBulkData
        {
            Type = type,
            LastName = "Smith",
            DateOfBirth = "1990-01-01",
            NationalInsuranceNumber = "AB123456C",
            EmailAddress = "parent@example.com",
            Reference = reference,
            Order = 7,
            ClientIdentifier = "row-7"
        };
        var check = new EligibilityCheck
        {
            EligibilityCheckID = Guid.NewGuid().ToString(),
            Type = type,
            Created = DateTime.UtcNow,
            Status = CheckEligibilityStatus.queuedForProcessing,
            CheckData = JsonConvert.SerializeObject(request)
        };
        _fakeInMemoryDb.CheckEligibilities.Add(check);
        await _fakeInMemoryDb.SaveChangesAsync();
        _moqEcsGateway.Setup(x => x.UseEcsforChecks).Returns("true");
        _moqEcsGateway.Setup(x => x.EcsCheck(
                It.IsAny<CheckProcessData>(), type, It.IsAny<string>()))
            .ReturnsAsync(new SoapCheckResponse { Status = "1", ErrorCode = "0", Qualifier = "" });

        var (status, _) = await _sut.ProcessCheckAsync(check.EligibilityCheckID);

        status.Should().Be(CheckEligibilityStatus.eligible);
        var stored = await _fakeInMemoryDb.CheckEligibilities.AsNoTracking()
            .SingleAsync(x => x.EligibilityCheckID == check.EligibilityCheckID);
        var storedData = JsonConvert.DeserializeObject<CheckProcessData>(stored.CheckData)!;
        storedData.Reference.Should().Be(reference?.Trim());
        storedData.Order.Should().Be(7);
        storedData.ClientIdentifier.Should().Be("row-7");
        storedData.EmailAddress.Should().Be("parent@example.com");
        stored.EligibilityCheckHashID.Should().NotBeNullOrEmpty();
        if (type == CheckEligibilityType.FreeSchoolMeals)
            storedData.EligibilityEndDate.Should().NotBeNullOrEmpty();
        var responseMapper = new EligibilityCheckDataResponseMapper(
            NullLogger<EligibilityCheckDataResponseMapper>.Instance,
            Mock.Of<ICheckEligibility>());
        responseMapper.MapCheckDataToResponse(stored).Reference.Should().Be(reference?.Trim());
    }

    [Test]
    public async Task ProcessCheckAsync_WorkingFamilies_PreservesReferenceWithAndWithoutMatchingEvent(
        [Values(true, false)] bool eventExists,
        [Values(null, "", "  Current  reference  ")] string? reference)
    {
        var request = new CheckEligibilityRequestWorkingFamiliesBulkData
        {
            Type = CheckEligibilityType.WorkingFamilies,
            EligibilityCode = "50012345678",
            LastName = "Smith",
            DateOfBirth = "2023-01-01",
            NationalInsuranceNumber = "AB123456C",
            Reference = reference,
            Order = 7,
            ClientIdentifier = "row-7"
        };
        var check = new EligibilityCheck
        {
            EligibilityCheckID = Guid.NewGuid().ToString(),
            Type = CheckEligibilityType.WorkingFamilies,
            Status = CheckEligibilityStatus.queuedForProcessing,
            CheckData = JsonConvert.SerializeObject(request)
        };
        _fakeInMemoryDb.CheckEligibilities.Add(check);
        if (eventExists)
        {
            var wfEvent = CreateWorkingFamiliesEvent(check);
            wfEvent.ParentFirstName = "Alex";
            wfEvent.ChildFirstName = "Sam";
            wfEvent.ChildLastName = "Smith";
            wfEvent.SubmissionDate = DateTime.UtcNow.Date.AddDays(-1);
            wfEvent.ValidityStartDate = wfEvent.SubmissionDate;
            wfEvent.DiscretionaryValidityStartDate = wfEvent.SubmissionDate;
            wfEvent.ValidityEndDate = DateTime.UtcNow.Date.AddDays(30);
            wfEvent.GracePeriodEndDate = DateTime.UtcNow.Date.AddDays(60);
            _fakeInMemoryDb.WorkingFamiliesEvents.Add(wfEvent);
        }
        await _fakeInMemoryDb.SaveChangesAsync();
        _moqEcsGateway.Setup(x => x.UseEcsforChecksWF).Returns("false");

        var (status, _) = await _sut.ProcessCheckAsync(check.EligibilityCheckID);

        status.Should().Be(eventExists ? CheckEligibilityStatus.eligible : CheckEligibilityStatus.notFound);
        var stored = await _fakeInMemoryDb.CheckEligibilities.AsNoTracking()
            .SingleAsync(x => x.EligibilityCheckID == check.EligibilityCheckID);
        var storedData = JsonConvert.DeserializeObject<CheckProcessData>(stored.CheckData)!;
        storedData.Reference.Should().Be(reference?.Trim());
        storedData.Order.Should().Be(7);
        storedData.ClientIdentifier.Should().Be("row-7");
        stored.EligibilityCheckHashID.Should().NotBeNullOrEmpty();
        if (eventExists)
            storedData.ValidityEndDate.Should().NotBeNullOrEmpty();
        var responseMapper = new EligibilityCheckDataResponseMapper(
            NullLogger<EligibilityCheckDataResponseMapper>.Instance,
            Mock.Of<ICheckEligibility>());
        responseMapper.MapCheckDataToResponse(stored).Reference.Should().Be(reference?.Trim());
    }

    private CheckingEngineGateway CreateCheckingEngineGateway()
    {
        return new CheckingEngineGateway(new NullLoggerFactory(), _fakeInMemoryDb,
            _configuration, _moqEcsGateway.Object, _moqDwpGateway.Object, _hashGateway, _localAuthority.Object,
            _eligibilityPolicy.Object, _moqWFTestScenarioFactory.Object, _moqStandardTestScenarioFactory.Object,
            _moqWorkingFamiliesEventGateway.Object, new WorkingFamiliesDualRunningCheckGateway(_fakeInMemoryDb));
    }

    private EligibilityCheck CreateWorkingFamiliesCheck(string eligibilityCode)
    {
        var checkData = new CheckProcessData
        {
            DateOfBirth = "2022-01-01",
            LastName = "SMITH",
            NationalInsuranceNumber = "AB123456C",
            EligibilityCode = eligibilityCode,
            Type = CheckEligibilityType.WorkingFamilies
        };

        return new EligibilityCheck
        {
            EligibilityCheckID = Guid.NewGuid().ToString(),
            Type = CheckEligibilityType.WorkingFamilies,
            Status = CheckEligibilityStatus.queuedForProcessing,
            IsDeleted = false,
            CheckData = JsonConvert.SerializeObject(checkData)
        };
    }

    private WorkingFamiliesEvent CreateWorkingFamiliesEvent(
        EligibilityCheck check,
        DateTime? validityStartDate = null,
        DateTime? validityEndDate = null,
        DateTime? gracePeriodEndDate = null,
        DateTime? discretionaryValidityStartDate = null)
    {
        var checkData = JsonConvert.DeserializeObject<CheckProcessData>(check.CheckData);
        var startDate = validityStartDate ?? DateTime.Today.AddDays(-1);

        return new WorkingFamiliesEvent
        {
            WorkingFamiliesEventID = Guid.NewGuid().ToString(),
            EligibilityCode = checkData.EligibilityCode,
            ChildFirstName = "Alex",
            ChildLastName = "Smith",
            ParentFirstName = "Sam",
            ParentNationalInsuranceNumber = checkData.NationalInsuranceNumber,
            ParentLastName = checkData.LastName,
            ChildDateOfBirth = DateTime.ParseExact(checkData.DateOfBirth, "yyyy-MM-dd", CultureInfo.InvariantCulture),
            SubmissionDate = startDate,
            ValidityStartDate = startDate,
            DiscretionaryValidityStartDate = discretionaryValidityStartDate ?? startDate,
            ValidityEndDate = validityEndDate ?? DateTime.Today.AddDays(1),
            GracePeriodEndDate = gracePeriodEndDate ?? DateTime.Today.AddDays(1)
        };
    }

    private CheckProcessData GetCheckProcessData(CheckEligibilityRequestData request)
    {
        return new CheckProcessData
        {
            DateOfBirth = request.DateOfBirth ?? "1990-01-01",
            LastName = request.LastName,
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
}
