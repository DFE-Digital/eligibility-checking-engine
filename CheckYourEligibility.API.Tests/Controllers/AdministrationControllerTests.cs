using CheckYourEligibility.API.Controllers;
using CheckYourEligibility.API.Tests.Properties;
using CheckYourEligibility.Core.Boundary.Responses;
using CheckYourEligibility.Core.Domain.Constants;
using CheckYourEligibility.Core.Gateways.Interfaces;
using CheckYourEligibility.Core.UseCases;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;

namespace CheckYourEligibility.API.Tests.Controllers;

public class AdministrationControllerTests : ControllerTestBase
{
    private Mock<IAudit> _mockAuditGateway;

    private Mock<ICleanUpEligibilityChecksUseCase> _mockCleanUpEligibilityChecksUseCase;

    private Mock<ICleanUpRateLimitEventsUseCase> _mockCleanUpRateLimitEventsUseCase;

    private Mock<IImportEstablishmentsUseCase> _mockImportEstablishmentsUseCase;

    private Mock<IImportFsmHMRCDataUseCase> _mockImportFsmHMRCDataUseCase;

    private Mock<IImportFsmHomeOfficeDataUseCase> _mockImportFsmHomeOfficeDataUseCase;

    private Mock<IImportMatsUseCase> _mockImportMatsUseCase;

    private Mock<IImportWfHMRCDataUseCase> _mockImportWfHMRCDataUseCase;

    private Mock<IUpdateEstablishmentsPrivateBetaUseCase> _mockUpdateEstablishmentsPrivateBetaUseCase;

    private AdministrationController _sut;

    [Test]
    public async Task Given_CleanUpRateLimitEvents_Should_Return_Status200OK()
    {
        // Arrange
        _mockCleanUpRateLimitEventsUseCase.Setup(cs => cs.Execute()).Returns(Task.CompletedTask);

        var expectedResult = new ObjectResult(new MessageResponse { Data = $"{Admin.RateLimitEventCleanse}" })
        { StatusCode = StatusCodes.Status200OK };

        // Act
        var response = await _sut.CleanUpRateLimitEvents();

        // Assert
        response.Should().BeEquivalentTo(expectedResult);
    }

    [Test]
    public async Task Given_ImportEstablishments_Should_Return_Status200OK()
    {
        // Arrange
        _mockImportEstablishmentsUseCase.Setup(cs => cs.Execute(It.IsAny<IFormFile>())).Returns(Task.CompletedTask);

        var content = Resources.small_gis;
        var fileName = "test.csv";
        var stream = new MemoryStream();
        var writer = new StreamWriter(stream);
        writer.Write(content);
        writer.Flush();
        stream.Position = 0;

        var file = new FormFile(stream, 0, stream.Length, fileName, fileName)
        {
            Headers = new HeaderDictionary(),
            ContentType = "text/csv"
        };
        var expectedResult =
            new ObjectResult(new MessageResponse { Data = $"{file.FileName} - {Admin.EstablishmentFileProcessed}" })
            { StatusCode = StatusCodes.Status200OK };

        // Act
        var response = await _sut.ImportEstablishments(file);

        // Assert
        response.Should().BeEquivalentTo(expectedResult);
    }

    [Test]
    public async Task Given_ImportEstablishments_Should_Return_Status400BadRequest()
    {
        // Arrange
        var expectedResult =
            new ObjectResult(new ErrorResponse { Errors = [new Error { Title = $"{Admin.CsvfileRequired}" }] })
            { StatusCode = StatusCodes.Status400BadRequest };

        // Setup mock to throw InvalidDataException
        _mockImportEstablishmentsUseCase
            .Setup(u => u.Execute(It.IsAny<IFormFile>()))
            .Throws(new InvalidDataException($"{Admin.CsvfileRequired}"));

        // Act
        var response = await _sut.ImportEstablishments(null);

        // Assert
        response.Should().BeEquivalentTo(expectedResult);
    }

    [TestCase(41, 0, "test.csv - HomeOffice File Processed. 41 rows imported.")]
    [TestCase(1, 0, "test.csv - HomeOffice File Processed. 1 row imported.")]
    [TestCase(7, 1, "test.csv - HomeOffice File Processed. 7 rows imported (1 without a family name).")]
    public async Task Given_ImportFsmHomeOfficeData_Should_Return_Status200OK(
        int rowsImported, int rowsWithoutFamilyName, string expectedMessage)
    {
        // Arrange
        _mockImportFsmHomeOfficeDataUseCase.Setup(cs => cs.Execute(It.IsAny<IFormFile>()))
            .ReturnsAsync(new HomeOfficeImportResult(rowsImported, rowsWithoutFamilyName));

        var content = Resources.HO_Data_small;
        var fileName = "test.csv";
        var stream = new MemoryStream();
        var writer = new StreamWriter(stream);
        writer.Write(content);
        writer.Flush();
        stream.Position = 0;

        var file = new FormFile(stream, 0, stream.Length, fileName, fileName)
        {
            Headers = new HeaderDictionary(),
            ContentType = "text/csv"
        };
        var expectedResult =
           new ObjectResult(new MessageResponse { Data = expectedMessage })
           { StatusCode = StatusCodes.Status200OK };

        // Act
        var response = await _sut.ImportFsmHomeOfficeData(file);

        // Assert
        response.Should().BeEquivalentTo(expectedResult);
    }

    [Test]
    public async Task Given_ImportFsmHMRCData_Should_Return_Status400BadRequest()
    {
        // Arrange
        var expectedResult =
            new ObjectResult(new ErrorResponse { Errors = [new Error { Title = $"{Admin.XmlfileRequired}" }] })
            { StatusCode = StatusCodes.Status400BadRequest };

        // Setup mock to throw InvalidDataException
        _mockImportFsmHMRCDataUseCase
            .Setup(u => u.Execute(It.IsAny<IFormFile>()))
            .Throws(new InvalidDataException($"{Admin.XmlfileRequired}"));

        // Act
        var response = await _sut.ImportFsmHMRCData(null);

        // Assert
        response.Should().BeEquivalentTo(expectedResult);
    }

    [Test]
    public async Task Given_ImportFsmHomeOfficeData_Should_Return_Status400BadRequest()
    {
        // Arrange
        var expectedResult =
            new ObjectResult(new ErrorResponse { Errors = [new Error { Title = $"{Admin.CsvfileRequired}" }] })
            { StatusCode = StatusCodes.Status400BadRequest };

        // Setup mock to throw InvalidDataException
        _mockImportFsmHomeOfficeDataUseCase
            .Setup(u => u.Execute(It.IsAny<IFormFile>()))
            .Throws(new InvalidDataException($"{Admin.CsvfileRequired}"));

        // Act
        var response = await _sut.ImportFsmHomeOfficeData(null);

        // Assert
        response.Should().BeEquivalentTo(expectedResult);
    }

    [Test]
    public async Task Given_ImportMats_Should_Return_Status200OK()
    {
        // Arrange
        _mockImportMatsUseCase.Setup(cs => cs.Execute(It.IsAny<IFormFile>())).Returns(Task.CompletedTask);

        var content = Resources.small_gis;
        var fileName = "test.csv";
        var stream = new MemoryStream();
        var writer = new StreamWriter(stream);
        writer.Write(content);
        writer.Flush();
        stream.Position = 0;

        var file = new FormFile(stream, 0, stream.Length, fileName, fileName)
        {
            Headers = new HeaderDictionary(),
            ContentType = "text/csv"
        };
        var expectedResult =
            new ObjectResult(new MessageResponse { Data = $"{file.FileName} - {Admin.MatFileProcessed}" })
            { StatusCode = StatusCodes.Status200OK };

        // Act
        var response = await _sut.ImportMultiAcademyTrusts(file);

        // Assert
        response.Should().BeEquivalentTo(expectedResult);
    }

    [Test]
    public async Task Given_ImportMats_Should_Return_Status400BadRequest()
    {
        // Arrange
        var expectedResult =
            new ObjectResult(new ErrorResponse { Errors = [new Error { Title = $"{Admin.CsvfileRequired}" }] })
            { StatusCode = StatusCodes.Status400BadRequest };

        // Setup mock to throw InvalidDataException
        _mockImportMatsUseCase
            .Setup(u => u.Execute(It.IsAny<IFormFile>()))
            .Throws(new InvalidDataException($"{Admin.CsvfileRequired}"));

        // Act
        var response = await _sut.ImportMultiAcademyTrusts(null);

        // Assert
        response.Should().BeEquivalentTo(expectedResult);
    }

    [Test]
    public async Task Given_ImportWfHMRCData_Should_Return_Status400BadRequest()
    {
        // Arrange
        var expectedResult =
            new ObjectResult(new ErrorResponse { Errors = [new Error { Title = $"{Admin.XmlfileRequired}" }] })
            { StatusCode = StatusCodes.Status400BadRequest };

        // Setup mock to throw InvalidDataException
        _mockImportWfHMRCDataUseCase
            .Setup(u => u.Execute(It.IsAny<IFormFile>()))
            .Throws(new InvalidDataException($"{Admin.XmlfileRequired}"));

        // Act
        var response = await _sut.ImportWfHMRCData(null);

        // Assert
        response.Should().BeEquivalentTo(expectedResult);
    }

    [Test]
    public async Task Given_UpdateEstablishmentsPrivateBeta_Should_Return_Status200OK()
    {
        // Arrange
        _mockUpdateEstablishmentsPrivateBetaUseCase.Setup(cs => cs.Execute(It.IsAny<IFormFile>())).Returns(Task.CompletedTask);

        var content = "EstablishmentId,InPrivateBeta\n100718,true\n142364,false";
        var fileName = "test.csv";
        var stream = new MemoryStream();
        var writer = new StreamWriter(stream);
        writer.Write(content);
        writer.Flush();
        stream.Position = 0;

        var file = new FormFile(stream, 0, stream.Length, fileName, fileName)
        {
            Headers = new HeaderDictionary(),
            ContentType = "text/csv"
        };
        var expectedResult =
            new ObjectResult(new MessageResponse { Data = $"{file.FileName} - {Admin.EstablishmentPrivateBetaUpdated}" })
            { StatusCode = StatusCodes.Status200OK };

        // Act
        var response = await _sut.UpdateEstablishmentsPrivateBeta(file);

        // Assert
        response.Should().BeEquivalentTo(expectedResult);
    }

    [Test]
    public async Task Given_UpdateEstablishmentsPrivateBeta_Should_Return_Status400BadRequest()
    {
        // Arrange
        var expectedResult =
            new ObjectResult(new ErrorResponse { Errors = [new Error { Title = $"{Admin.CsvfileRequired}" }] })
            { StatusCode = StatusCodes.Status400BadRequest };

        // Setup mock to throw InvalidDataException
        _mockUpdateEstablishmentsPrivateBetaUseCase
            .Setup(u => u.Execute(It.IsAny<IFormFile>()))
            .Throws(new InvalidDataException($"{Admin.CsvfileRequired}"));

        // Act
        var response = await _sut.UpdateEstablishmentsPrivateBeta(null);

        // Assert
        response.Should().BeEquivalentTo(expectedResult);
    }

    [SetUp]
    public void Setup()
    {
        _mockCleanUpEligibilityChecksUseCase = new Mock<ICleanUpEligibilityChecksUseCase>(MockBehavior.Strict);
        _mockCleanUpRateLimitEventsUseCase = new Mock<ICleanUpRateLimitEventsUseCase>(MockBehavior.Strict);
        _mockImportEstablishmentsUseCase = new Mock<IImportEstablishmentsUseCase>(MockBehavior.Strict);
        _mockImportMatsUseCase = new Mock<IImportMatsUseCase>(MockBehavior.Strict);
        _mockImportFsmHomeOfficeDataUseCase = new Mock<IImportFsmHomeOfficeDataUseCase>(MockBehavior.Strict);
        _mockImportFsmHMRCDataUseCase = new Mock<IImportFsmHMRCDataUseCase>(MockBehavior.Strict);
        _mockImportWfHMRCDataUseCase = new Mock<IImportWfHMRCDataUseCase>(MockBehavior.Strict);
        _mockUpdateEstablishmentsPrivateBetaUseCase = new Mock<IUpdateEstablishmentsPrivateBetaUseCase>(MockBehavior.Strict);
        _mockAuditGateway = new Mock<IAudit>(MockBehavior.Strict);
        _sut = new AdministrationController(
            _mockCleanUpEligibilityChecksUseCase.Object,
            _mockCleanUpRateLimitEventsUseCase.Object,
            _mockImportEstablishmentsUseCase.Object,
            _mockImportMatsUseCase.Object,
            _mockImportFsmHomeOfficeDataUseCase.Object,
            _mockImportFsmHMRCDataUseCase.Object,
            _mockImportWfHMRCDataUseCase.Object,
            _mockUpdateEstablishmentsPrivateBetaUseCase.Object,
            _mockAuditGateway.Object);
    }

    [TearDown]
    public void Teardown()
    {
        _mockCleanUpEligibilityChecksUseCase.VerifyAll();
        _mockImportEstablishmentsUseCase.VerifyAll();
        _mockImportMatsUseCase.VerifyAll();
        _mockImportFsmHomeOfficeDataUseCase.VerifyAll();
        _mockImportFsmHMRCDataUseCase.VerifyAll();
        _mockUpdateEstablishmentsPrivateBetaUseCase.VerifyAll();
    }
}
