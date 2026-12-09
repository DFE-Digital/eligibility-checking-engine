// Ignore Spelling: Fsm

using AutoMapper;
using CheckYourEligibility.API.Boundary.Requests;
using CheckYourEligibility.API.Boundary.Responses;
using CheckYourEligibility.API.Domain;
using CheckYourEligibility.API.Domain.Enums;
using CheckYourEligibility.API.Domain.Exceptions;
using CheckYourEligibility.API.Gateways.Interfaces;
using CheckYourEligibility.API.Helpers;
using Microsoft.EntityFrameworkCore;
using System.Globalization;
using ApplicationEvidence = CheckYourEligibility.API.Domain.ApplicationEvidence;
using ApplicationStatus = CheckYourEligibility.API.Domain.Enums.ApplicationStatus;
using Establishment = CheckYourEligibility.API.Domain.Establishment;

namespace CheckYourEligibility.API.Gateways;

public class ApplicationGateway : IApplication
{
    protected readonly IMapper _mapper;

    private const int referenceMaxValue = 99999999;

    private static Random randomNumber;

    private readonly IEligibilityCheckContext _db;

    private readonly int _hashCheckDays;

    private readonly int _hashCheckDaysWF;

    private readonly ILogger _logger;

    public ApplicationGateway(ILoggerFactory logger, IEligibilityCheckContext dbContext, IMapper mapper,
        IConfiguration configuration)
    {
        _logger = logger.CreateLogger("ServiceCheckEligibility");
        _db = dbContext;
        _mapper = mapper;

        randomNumber ??= new Random(referenceMaxValue);
        _hashCheckDays = configuration.GetValue<short>("HashCheckDays");
        _hashCheckDaysWF = configuration.GetValue<short>("HashCheckDaysWF");
    }

    public async Task<ApplicationResponse> PostApplication(ApplicationRequestData data)
    {
        try
        {
            var item = _mapper.Map<Application>(data);
            var hashCheck = GetHash(data.Type, item);
            if (hashCheck == null) throw new Exception($"No Check found. Type:- {data.Type}");
            item.ApplicationID = Guid.NewGuid().ToString();
            item.Type = hashCheck.Type;
            item.Reference = GetReference();
            item.EligibilityCheckHashID = hashCheck?.EligibilityCheckHashID;
            item.Created = DateTime.UtcNow;
            item.Updated = DateTime.UtcNow;

            if (hashCheck.Outcome == CheckEligibilityStatus.eligible)
                item.Status = ApplicationStatus.Entitled;
            else
                item.Status = ApplicationStatus.SentForReview;
            item.Tier = hashCheck.Tier;

            // If status is Entitled, calculate and set EligibilityEndDate
            if (item.Status == ApplicationStatus.Entitled)
            {
                item.EligibilityEndDate = EligibilityCheckHelper.GetEligibilityEndDateFSM(item.Created);
            }

            try
            {
                var establishment = _db.Establishments
                    .Include(x => x.LocalAuthority)
                    .First(x => x.EstablishmentID == data.Establishment);
                item.LocalAuthorityID = establishment.LocalAuthorityID;
            }
            catch (Exception ex)
            {
                throw new Exception($"Unable to find school:- {data.Establishment}, {ex.Message}");
            }

            if (data.Evidence != null && data.Evidence.Any())
                foreach (var evidenceItem in data.Evidence)
                    item.Evidence.Add(new ApplicationEvidence
                    {
                        FileName = evidenceItem.FileName,
                        FileType = evidenceItem.FileType,
                        StorageAccountReference = evidenceItem.StorageAccountReference
                    });

            await _db.Applications.AddAsync(item);
            await AddStatusHistory(item, ApplicationStatus.Entitled, item.Tier);

            await _db.SaveChangesAsync();

            var saved = _db.Applications
                .First(x => x.ApplicationID == item.ApplicationID);

            return await GetApplication(saved.ApplicationID);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Db post application");
            throw;
        }
    }

    public async Task<ApplicationResponse?> GetApplication(string guid)
    {
        var result = await _db.Applications
            .Where(x => x.ApplicationID == guid)
            .Include(x => x.Statuses)
            .Include(x => x.Establishment)
            .ThenInclude(x => x.LocalAuthority)
            .Include(x => x.User)
            .Include(x => x.EligibilityCheckHash)
            .Include(x => x.Evidence)
            .FirstOrDefaultAsync();
        if (result != null)
        {
            var item = _mapper.Map<ApplicationResponse>(result);
            item.CheckOutcome = new ApplicationResponse.ApplicationHash
            {
                Outcome = result.EligibilityCheckHash?.Outcome.ToString(),
                Tier = result.EligibilityCheckHash?.Tier.ToString()
            };
            item.Tier = result.Tier?.ToString();
            return item;
        }

        return null;
    }

    public async Task<ApplicationSearchResponse> GetApplications(ApplicationSearchRequest model)
    {
        var query = BuildApplicationQuery(model.Data!);

        var totalRecords = await query.CountAsync();
        var totalPages = (int)Math.Ceiling((double)totalRecords / model.PageSize);

        // Pagination
        int pageNumber = model.PageNumber <= 0 ? 1 : model.PageNumber;
        if (model.Meta?.PageNumber > pageNumber) pageNumber = model.Meta.PageNumber;
        int pageSize = model.PageSize;
        if (model.Meta?.PageSize > pageSize) pageSize = model.Meta.PageSize;
        var page = query.Skip((pageNumber - 1) * pageSize).Take(pageSize);
        var results = await LoadApplicationResults(page);
        return CreateSearchResponse(results, totalRecords, totalPages);
    }

    /// <inheritdoc />
    public async Task<ApplicationSearchResponse> ExportApplications(ApplicationSearchRequestData filters)
    {
        var results = await LoadApplicationResults(BuildApplicationQuery(filters));
        return CreateSearchResponse(results, results.Count, results.Count == 0 ? 0 : 1);
    }

    private static ApplicationSearchResponse CreateSearchResponse(List<ApplicationResponse> results, int totalRecords,
        int totalPages)
    {
        return new ApplicationSearchResponse
        {
            Data = results,
            TotalRecords = totalRecords,
            TotalPages = totalPages,
            Meta = new ApplicationSearchResponseMeta()
            {
                TotalRecords = totalRecords,
                TotalPages = totalPages,
            }
        };
    }

    public async Task<ApplicationUpdateResponse> UpdateApplication(string guid, ApplicationUpdateData data)
    {
        var result = await _db.Applications.FirstOrDefaultAsync(x => x.ApplicationID == guid);
        if (result != null)
        {
            if (data.EstablishmentUrn.HasValue)
            {
                var establishment = await _db.Establishments.FirstOrDefaultAsync(x => x.EstablishmentID == data.EstablishmentUrn.Value);
                if (establishment == null)
                {
                    throw new KeyNotFoundException($"Establishment with URN {data.EstablishmentUrn} not found.");
                }
                result.EstablishmentId = establishment.EstablishmentID;
            }

            var statusChanged = data.Status.HasValue;
            var tierChanged = data.Tier.HasValue;

            if (data.Status.HasValue)
            {
                result.Status = data.Status;

                // If status is updated to Entitled/ReviewedEntitled, calculate and set EligibilityEndDate
                if (data.Status == ApplicationStatus.Entitled || data.Status == ApplicationStatus.ReviewedEntitled)
                {
                    result.EligibilityEndDate = EligibilityCheckHelper.GetEligibilityEndDateFSM(result.Created);
                }
            }

            if (data.Tier.HasValue)
            {
                result.Tier = data.Tier;
            }

            // Record a single history entry capturing the resulting Status and Tier whenever
            // either one changes, so tier-only decision changes are tracked too.
            if ((statusChanged || tierChanged) && result.Status.HasValue)
            {
                await AddStatusHistory(result, result.Status.Value, result.Tier);
            }

            result.Updated = DateTime.UtcNow;
            var updates = await _db.SaveChangesAsync();
            return new ApplicationUpdateResponse
            {
                Data = new ApplicationUpdateDataResponse
                {
                    Status = result.Status?.ToString(),
                    Tier = result.Tier?.ToString(),
                    EligibilityEndDate = result.EligibilityEndDate,
                    EstablishmentUrn = data.EstablishmentUrn
                }
            };
        }

        return null;
    }

    public async Task<ApplicationUpdateResponse> UpdateApplicationByReference(string reference, ApplicationUpdateData data)
    {
        var result = await _db.Applications.FirstOrDefaultAsync(x => x.Reference == reference);
        if (result != null)
        {
            if (data.EstablishmentUrn.HasValue)
            {
                var establishment = await _db.Establishments.FirstOrDefaultAsync(x => x.EstablishmentID == data.EstablishmentUrn.Value);
                if (establishment == null)
                {
                    throw new KeyNotFoundException($"Establishment with URN {data.EstablishmentUrn} not found.");
                }
                result.EstablishmentId = establishment.EstablishmentID;
            }

            var statusChanged = data.Status.HasValue;
            var tierChanged = data.Tier.HasValue;

            if (data.Status.HasValue)
            {
                result.Status = data.Status;
            }

            if (data.Tier.HasValue)
            {
                result.Tier = data.Tier;
            }

            if ((statusChanged || tierChanged) && result.Status.HasValue)
            {
                await AddStatusHistory(result, result.Status.Value, result.Tier);
            }

            result.Updated = DateTime.UtcNow;
            var updates = await _db.SaveChangesAsync();
            return new ApplicationUpdateResponse
            { Data = new ApplicationUpdateDataResponse { Status = result.Status?.ToString(), EstablishmentUrn = data.EstablishmentUrn } };
        }

        return null;
    }

    /// <summary>
    /// Gets the local authority ID for an establishment
    /// </summary>
    /// <param name="establishmentId">The establishment ID</param>
    /// <returns>The local authority ID</returns>
    //TODO: This method should live in its own MAT gateway
    public async Task<int> GetLocalAuthorityIdForEstablishment(int establishmentId)
    {
        try
        {
            var localAuthorityId = await _db.Establishments
                .Where(x => x.EstablishmentID == establishmentId)
                .Select(x => x.LocalAuthorityID)
                .FirstAsync();

            return localAuthorityId;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Unable to find school:- {establishmentId}");
            throw new NotFoundException($"Unable to find school:- {establishmentId}, {ex.Message}");
        }
    }

    /// <summary>
    /// Gets the multi academy trust ID for an establishment
    /// </summary>
    /// <param name="establishmentId">The establishment ID</param>
    /// <returns>The multi academy trust ID</returns>
    //TODO: This method should live in its own MAT gateway
    public async Task<int> GetMultiAcademyTrustIdForEstablishment(int establishmentId)
    {
        var multiAcademyTrustId = await _db.MultiAcademyTrustEstablishments
            .Where(x => x.EstablishmentID == establishmentId)
            .Select(x => x.MultiAcademyTrustID)
            .FirstOrDefaultAsync();
        return multiAcademyTrustId;
    }

    /// <summary>
    /// Get the local authority ID based on application ID
    /// </summary>
    /// <param name="applicationId">The application ID</param>
    /// <returns>The local authority ID</returns>
    public async Task<int> GetLocalAuthorityIdForApplication(string applicationId)
    {
        try
        {
            var localAuthorityId = await _db.Applications
                .Where(x => x.ApplicationID == applicationId)
                .Select(x => x.LocalAuthorityID)
                .FirstAsync();

            return localAuthorityId;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Unable to find application:- {applicationId?.Replace(Environment.NewLine, "")}");
            throw new NotFoundException($"Unable to find application:- {applicationId}, {ex.Message}");
        }
    }

    public async Task<int> GetLocalAuthorityIdForApplicationByReference(string reference)
    {
        var application = await _db.Applications
            .Where(x => x.Reference == reference)
            .Select(x => new { x.LocalAuthorityID })
            .FirstOrDefaultAsync();

        if (application == null)
        {
            throw new NotFoundException($"Application with reference {reference} not found");
        }

        return application.LocalAuthorityID;
    }

    /// <summary>
    /// Gets establishment information by URN
    /// </summary>
    /// <param name="urn">The establishment URN</param>
    /// <returns>Tuple containing existence flag, establishment ID, and local authority ID</returns>
    //TODO: This method should live in its own Establishment gateway

    public async Task<(bool exists, int establishmentId, int localAuthorityId)> GetEstablishmentByUrn(string urn)
    {
        try
        {
            if (!int.TryParse(urn, out var establishmentId))
            {
                return (false, 0, 0);
            }

            var establishment = await _db.Establishments
                .Where(x => x.EstablishmentID == establishmentId)
                .Select(x => new { x.EstablishmentID, x.LocalAuthorityID })
                .FirstOrDefaultAsync();

            if (establishment == null)
            {
                return (false, 0, 0);
            }

            return (true, establishment.EstablishmentID, establishment.LocalAuthorityID);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error finding establishment with URN: {urn}");
            return (false, 0, 0);
        }
    }

    /// <summary>
    /// Bulk imports applications without creating eligibility check hashes
    /// </summary>
    /// <param name="applications">Collection of applications to import</param>
    /// <returns>Task</returns>
    public Task BulkImportApplications(IEnumerable<Application> applications)
    {
        try
        {
            var applicationsList = applications.ToList();

            if (!applicationsList.Any())
            {
                _logger.LogInformation("No applications to import");
                return Task.CompletedTask;
            }

            _logger.LogInformation($"Starting bulk import of {applicationsList.Count} applications");

            // Record the initial status (and tier) of each imported application in the status history,
            // matching what happens when an application is created individually (AddStatusHistory).
            var statusHistory = applicationsList.Select(application => new Domain.ApplicationStatus
            {
                ApplicationStatusID = Guid.NewGuid().ToString(),
                ApplicationID = application.ApplicationID,
                Type = application.Status ?? ApplicationStatus.Receiving,
                Tier = application.Tier,
                TimeStamp = application.Created
            }).ToList();

            // Use the bulk insert method from the context
            _db.BulkInsert_Applications(applicationsList, statusHistory);

            _logger.LogInformation($"Successfully imported {applicationsList.Count} applications");

            // Track metrics

            return Task.CompletedTask;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during bulk application import");
            throw;
        }
    }

    /// <summary>
    /// Gets establishment entity by URN (Unique Reference Number)
    /// </summary>
    /// <param name="urn">School URN as string</param>
    /// <returns>Establishment entity or null if not found</returns>
    //TODO: This method should live in its own Establishment gateway

    public async Task<Establishment?> GetEstablishmentEntityByUrn(string urn)
    {
        if (string.IsNullOrWhiteSpace(urn) || !int.TryParse(urn, out var establishmentId))
        {
            return null;
        }

        return await _db.Establishments
            .FirstOrDefaultAsync(e => e.EstablishmentID == establishmentId);
    }

    /// <summary>
    /// Gets multiple establishment entities by their URNs in bulk
    /// </summary>
    /// <param name="urns">Collection of School URNs as strings</param>
    /// <returns>Dictionary mapping URN to establishment entity</returns>
    //TODO: This method should live in its own Establishment gateway
    public async Task<Dictionary<string, Establishment>> GetEstablishmentEntitiesByUrns(
        IEnumerable<string> urns)
    {
        if (urns == null || !urns.Any())
        {
            return new Dictionary<string, Establishment>();
        }

        // Filter out invalid URNs and convert to integers
        var validUrns = urns
            .Where(urn => !string.IsNullOrWhiteSpace(urn) && int.TryParse(urn, out _))
            .Select(urn => new { OriginalUrn = urn, EstablishmentId = int.Parse(urn) })
            .ToList();

        if (!validUrns.Any())
        {
            return new Dictionary<string, Establishment>();
        }

        // Get all establishments in a single query
        var establishmentIds = validUrns.Select(v => v.EstablishmentId).ToList();
        var establishments = await _db.Establishments
            .Where(e => establishmentIds.Contains(e.EstablishmentID))
            .ToListAsync();

        // Create dictionary mapping original URN string to establishment
        var result = new Dictionary<string, Establishment>();

        foreach (var validUrn in validUrns)
        {
            var establishment = establishments.FirstOrDefault(e => e.EstablishmentID == validUrn.EstablishmentId);
            if (establishment != null)
            {
                result[validUrn.OriginalUrn] = establishment;
            }
        }

        return result;
    }

    /// <summary>
    /// Deletes an application by GUID
    /// </summary>
    /// <param name="guid">Application GUID</param>
    /// <returns>True if deleted successfully, false if not found</returns>
    public async Task<bool> DeleteApplication(string guid)
    {
        try
        {
            var application = await _db.Applications
                .Include(x => x.Statuses)
                .Include(x => x.Evidence)
                .FirstOrDefaultAsync(x => x.ApplicationID == guid);

            if (application == null)
            {
                return false;
            }

            // Remove related status history
            if (application.Statuses.Any())
            {
                _db.ApplicationStatuses.RemoveRange(application.Statuses);
            }

            // Remove the application
            _db.Applications.Remove(application);

            await _db.SaveChangesAsync();

            _logger.LogInformation($"Application {guid.Replace(Environment.NewLine, "")} deleted successfully");

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error deleting application {guid?.Replace(Environment.NewLine, "")}");
            throw;
        }
    }

    /// <summary>
    /// Restores an archived application to its most recent non-archived status.
    /// </summary>
    /// <param name="guid">The application GUID to restore.</param>
    /// <returns>An ApplicationStatusRestoreResponse containing the restored status and updated timestamp.</returns>
    public async Task<ApplicationStatusRestoreResponse> RestoreArchivedApplicationStatus(string guid)
    {
        var application = await _db.Applications
            .FirstOrDefaultAsync(x => x.ApplicationID == guid);

        if (application == null)
            throw new NotFoundException();

        if (application.Status != ApplicationStatus.Archived)
            throw new BadRequest("Only archived applications can be restored");

        var lastStatus = await _db.ApplicationStatuses
            .Where(x => x.ApplicationID == guid && x.Type != ApplicationStatus.Archived)
            .OrderByDescending(x => x.TimeStamp)
            .FirstOrDefaultAsync();

        if (lastStatus == null)
            throw new BadRequest("No previous non-archived status found for this application, unable to restore");

        application.Status = lastStatus.Type;
        application.Updated = DateTime.UtcNow;

        await AddStatusHistory(application, application.Status.Value, application.Tier);
        await _db.SaveChangesAsync();

        return new ApplicationStatusRestoreResponse
        {
            Data = new ApplicationStatusRestoreResponseData
            {
                Status = application.Status.Value.ToString(),
                Tier = application.Tier?.ToString(),
                Updated = application.Updated
            }
        };
    }

    #region Private

    private async Task<List<ApplicationResponse>> LoadApplicationResults(IQueryable<Application> query)
    {
        var applications = await query
            .Include(x => x.Statuses)
            .Include(x => x.Establishment)
            .ThenInclude(x => x.LocalAuthority)
            .Include(x => x.User)
            .Include(x => x.Evidence)
            .Include(x => x.EligibilityCheckHash)
            .ToListAsync();

        return _mapper.Map<List<ApplicationResponse>>(applications);
    }

    private IQueryable<Application> BuildApplicationQuery(ApplicationSearchRequestData filters)
    {
        IQueryable<Application> query = _db.Applications;

        if (filters.StatusDescriptions != null && filters.StatusDescriptions.Any())
        {
            var statusValuesOnly = filters.StatusDescriptions.Where(x => !x.Contains('.')).ToList();
            var statusAndTiers = filters.StatusDescriptions.Where(x => x.Contains('.')).ToList();
            query = query.Where(a =>
                statusValuesOnly.Contains(a.Status.Value.ToString())
                || statusAndTiers.Contains(a.Status.Value.ToString() + "." + a.Tier.Value.ToString())
            );
        }
        if (filters.Statuses != null && filters.Statuses.Any())
        {
            query = query.Where(a => filters.Statuses.Contains(a.Status.Value));
        }

        query = query.Where(x => x.Type == filters.Type);

        // Clause for specific establishment if provided, or for set of establishments if only MAT provided
        if (filters.Establishment != null)
        {
            query = query.Where(x => x.EstablishmentId == filters.Establishment);
        }
        else if (filters.MultiAcademyTrust != null)
        {
            List<int> establishmentIds = GetMatSchoolIds(filters.MultiAcademyTrust.Value);
            query = query.Where(x => establishmentIds.Contains(x.EstablishmentId));
        }
        if (filters.LocalAuthority != null)
            query = query.Where(x => x.LocalAuthorityID == filters.LocalAuthority);

        if (!string.IsNullOrEmpty(filters.ParentNationalInsuranceNumber))
            query = query.Where(x => x.ParentNationalInsuranceNumber == filters.ParentNationalInsuranceNumber);
        if (!string.IsNullOrEmpty(filters.ParentLastName))
            query = query.Where(x => x.ParentLastName == filters.ParentLastName);
        if (!string.IsNullOrEmpty(filters.ParentNationalAsylumSeekerServiceNumber))
            query = query.Where(x =>
                x.ParentNationalAsylumSeekerServiceNumber == filters.ParentNationalAsylumSeekerServiceNumber);
        if (!string.IsNullOrEmpty(filters.ParentDateOfBirth))
            query = query.Where(x =>
                x.ParentDateOfBirth == DateTime.ParseExact(filters.ParentDateOfBirth, "yyyy-MM-dd",
                    CultureInfo.InvariantCulture));
        if (!string.IsNullOrEmpty(filters.ChildLastName))
            query = query.Where(x => x.ChildLastName == filters.ChildLastName);
        if (!string.IsNullOrEmpty(filters.ChildDateOfBirth))
            query = query.Where(x =>
                x.ChildDateOfBirth == DateTime.ParseExact(filters.ChildDateOfBirth, "yyyy-MM-dd",
                    CultureInfo.InvariantCulture));
        if (!string.IsNullOrEmpty(filters.Reference))
            query = query.Where(x => x.Reference == filters.Reference);
        if (filters.DateRange != null)
            query = query.Where(x =>
                x.Created > filters.DateRange.DateFrom && x.Created < filters.DateRange.DateTo);
        if (!string.IsNullOrEmpty(filters.Keyword))
        {
            string[] keywords = filters.Keyword.Split(' ');
            foreach (var keyword in keywords)
                query = query.Where(
                    x =>
                        x.Reference.Contains(keyword) ||
                        EF.Functions.Collate(x.ChildFirstName, "SQL_Latin1_General_CP1_CI_AI").Contains(keyword) ||
                        EF.Functions.Collate(x.ChildLastName, "SQL_Latin1_General_CP1_CI_AI").Contains(keyword) ||
                        EF.Functions.Collate(x.ParentFirstName, "SQL_Latin1_General_CP1_CI_AI").Contains(keyword) ||
                        EF.Functions.Collate(x.ParentLastName, "SQL_Latin1_General_CP1_CI_AI").Contains(keyword) ||
                        x.ParentNationalInsuranceNumber.Contains(keyword) ||
                        x.ParentNationalAsylumSeekerServiceNumber.Contains(keyword) ||
                        x.ParentEmail.Contains(keyword) ||
                        x.Establishment.EstablishmentName.Contains(keyword)
                );
        }

        return query.OrderBy(x => x.Created);
    }

    private string GetReference()
    {
        const int maxAttempts = 5;

        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            // timestamp ticks to genereate a reference
            var timestamp = DateTime.UtcNow.Ticks.ToString();
            var reference = timestamp.Substring(timestamp.Length - 8);

            if (_db.Applications.FirstOrDefault(x => x.Reference == reference) == null) return reference;

            // Reference exists, wait a bit and try again
            Task.Delay(5).Wait();
        }

        // Fallback: add a random suffix to virtually guarantee uniqueness
        var finalTimestamp = DateTime.UtcNow.Ticks.ToString();
        var randomSuffix = randomNumber.Next(10, 100).ToString();
        var fallbackReference = finalTimestamp.Substring(finalTimestamp.Length - 6) + randomSuffix;

        // safe check for uniqueness
        if (_db.Applications.FirstOrDefault(x => x.Reference == fallbackReference) == null) return fallbackReference;

        // Final fallback
        return Guid.NewGuid().ToString("N").Substring(0, 8);
    }

    //TODO: Doesn't this exist as a static method elsewhere?
    private EligibilityCheckHash? GetHash(CheckEligibilityType type, Application data)
    {
        var hash = CheckEligibilityGateway.GetHash(new CheckProcessData
        {
            DateOfBirth = data.ParentDateOfBirth.ToString("yyyy-MM-dd"),
            NationalInsuranceNumber = data.ParentNationalInsuranceNumber,
            NationalAsylumSeekerServiceNumber = data.ParentNationalAsylumSeekerServiceNumber,
            LastName = data.ParentLastName.ToUpper(),
            Type = type
        });
        return _db.EligibilityCheckHashes.OrderByDescending(x => x.TimeStamp).FirstOrDefault(x => x.Hash == hash);
    }

    private async Task AddStatusHistory(Application application, ApplicationStatus applicationStatus, EligibilityTier? tier = null)
    {
        var status = new Domain.ApplicationStatus
        {
            ApplicationStatusID = Guid.NewGuid().ToString(),
            ApplicationID = application.ApplicationID,
            Type = applicationStatus,
            Tier = tier,
            TimeStamp = DateTime.UtcNow
        };
        await _db.ApplicationStatuses.AddAsync(status);
    }

    //TODO: This method should live in its own MAT gateway
    private List<int> GetMatSchoolIds(int matId)
    {
        return _db.MultiAcademyTrustEstablishments.Where(x => x.MultiAcademyTrustID == matId).Select(x => x.EstablishmentID).ToList();
    }

    #endregion Private
}
