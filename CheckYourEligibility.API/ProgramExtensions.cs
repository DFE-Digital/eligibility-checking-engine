using CheckYourEligibility.API.Adapters;
using CheckYourEligibility.API.Domain;
using CheckYourEligibility.API.Domain.Authorization;
using CheckYourEligibility.API.Domain.Enums;
using CheckYourEligibility.API.Extensions;
using CheckYourEligibility.API.Extensions.Authorization;
using CheckYourEligibility.API.Filters;
using CheckYourEligibility.API.Gateways;
using CheckYourEligibility.API.Gateways.Interfaces;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Azure;
using Microsoft.IdentityModel.Tokens;
using System.Diagnostics.CodeAnalysis;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
namespace CheckYourEligibility.API;

[ExcludeFromCodeCoverage(Justification = "extension of program")]
public static class ProgramExtensions
{
    public static IServiceCollection AddDatabase(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetValue<string>("ConnectionString");

        services.AddDbContextFactory<EligibilityCheckContext>(options =>
          options.UseSqlServer(
              connectionString,
              x => x.MigrationsAssembly("CheckYourEligibility.API")), lifetime: ServiceLifetime.Scoped);

        services.AddDbContext<IEligibilityCheckContext, EligibilityCheckContext>(options =>
            options.UseSqlServer(
                connectionString,
                x => x.MigrationsAssembly("CheckYourEligibility.API"))

        );

        return services;
    }

    public static IServiceCollection AddAzureClients(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetValue<string>("Queue:ConnectionString");
        services.AddAzureClients(builder => { builder.AddQueueServiceClient(connectionString); });
        return services;
    }

    public static IServiceCollection AddServices(this IServiceCollection services)
    {
        services.AddTransient<ICheckEligibility, CheckEligibilityGateway>();
        services.AddTransient<IEligibilityCheckReporting, EligibilityCheckReportingGateway>();
        services.AddTransient<IBulkCheck, BulkCheckGateway>();
        services.AddTransient<ICreateApplicationsFromBulkCheck, CreateApplicationsFromBulkCheckGateway>();
        services.AddTransient<ICheckingEngine, CheckingEngineGateway>();
        services.AddTransient<IStorageQueue, StorageQueueGateway>();
        services.AddTransient<IApplication, ApplicationGateway>();
        services.AddTransient<ILocalAuthority, LocalAuthorityGateway>();
        services.AddTransient<IAdministration, AdministrationGateway>();
        services.AddTransient<INotify, NotifyGateway>();
        services.AddSingleton<INotificationClientFactory, NotificationClientFactory>();
        services.AddTransient<IEcsAdapter, EcsAdapter>();
        services.AddTransient<IEstablishmentSearch, EstablishmentSearchGateway>();
        services.AddTransient<IUsers, UsersGateway>();
        services.AddTransient<IAudit, AuditGateway>();
        services.AddTransient<IHash, HashGateway>();
        services.AddTransient<IRateLimit, RateLimitGateway>();
        services.AddTransient<IWorkingFamiliesReporting, WorkingFamiliesReportingGateway>();
        services.AddTransient<IWorkingFamiliesDualRunningCheck, WorkingFamiliesDualRunningCheckGateway>();
        services.AddTransient<IWorkingFamiliesEvent, WorkingFamiliesEventGateway>();
        services.AddTransient<IMultiAcademyTrust, MultiAcademyTrustGateway>();
        services.AddTransient<IEligibilityPolicy, EligibilityPolicyGateway>();
        services.AddTransient<IFosterFamilies, FosterFamiliesGateway>();
        services.AddTransient<IEstablishmentManagement, EstablishmentManagementGateway>();
        services.AddTransient<ITemporaryCodeUpload, TemporaryCodeUploadGateway>();
        services.AddTransient<IWorkingFamiliesCorrection, WorkingFamiliesCorrectionGateway>();
        return services;
    }


    public static IServiceCollection AddExternalServices(this IServiceCollection services, IConfiguration configuration)
    {
        var monitorDwpCertificateErrors = configuration.GetValue<bool>("Dwp:MonitorServerCertificateErrors");

        services.AddHttpClient("Dwp", client =>
        {
            client.BaseAddress = new Uri(configuration["Dwp:BaseUrl"]);
        }).RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(sp =>
        {
            var privateKeyBytes = Convert.FromBase64String(configuration["Dwp:ApiCertificate"]);
            var cert = new X509Certificate2(privateKeyBytes, (string)null, X509KeyStorageFlags.MachineKeySet);
            var handler = new HttpClientHandler();
            handler.ClientCertificates.Add(cert);
            if (monitorDwpCertificateErrors)
            {
                var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger("DwpTls");
                logger.LogWarning("DWP TLS certificate monitoring is enabled; invalid server certificates will be accepted.");
                bool MonitorServerCertificate(HttpRequestMessage request, X509Certificate2? certificate, X509Chain? chain, SslPolicyErrors errors)
                {
                    if (errors != SslPolicyErrors.None)
                    {
                        logger.LogWarning("DWP TLS server certificate validation failed: {TlsPolicyErrors}. The connection was allowed in monitoring mode.", errors);
                        if (chain == null)
                        {
                            logger.LogWarning("DWP TLS server certificate chain details are unavailable.");
                        }
                        else
                        {
                            var chainStatuses = string.Join(", ", chain.ChainStatus.Select(status => status.Status).DefaultIfEmpty(X509ChainStatusFlags.NoError));
                            logger.LogWarning("DWP TLS server certificate chain has {ChainElementCount} elements. Overall chain status: {ChainStatus}.",
                                chain.ChainElements.Count, chainStatuses);

                            for (var index = 0; index < chain.ChainElements.Count; index++)
                            {
                                var element = chain.ChainElements[index];
                                var statuses = string.Join(", ", element.ChainElementStatus.Select(status => status.Status).DefaultIfEmpty(X509ChainStatusFlags.NoError));
                                logger.LogWarning(
                                    "DWP TLS certificate chain element {ChainIndex}: thumbprint {Thumbprint}, valid from {ValidFromUtc:O} to {ValidToUtc:O}, status {ChainElementStatus}.",
                                    index, element.Certificate.Thumbprint, element.Certificate.NotBefore.ToUniversalTime(),
                                    element.Certificate.NotAfter.ToUniversalTime(), statuses);
                            }
                        }
                    }

                    return true;
                }

                handler.ServerCertificateCustomValidationCallback = MonitorServerCertificate;
            }
            return handler;
        })
    .AddPolicyHandler((sp, msg) =>
    {
        var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger("PollyRetry");
        return HttpClientPolicies.GetRetryPolicyWithJitter(logger, "DWP");
    }).AddPolicyHandler(HttpClientPolicies.GetCircuitBreakerPolicy());

        // Register DwpAdapter as singleton, inject IHttpClientFactory
        services.AddSingleton<IDwpAdapter>(sp =>
        {
            var loggerFactory = sp.GetRequiredService<ILoggerFactory>();
            var httpClientFactory = sp.GetRequiredService<IHttpClientFactory>();
            var httpClient = httpClientFactory.CreateClient("Dwp");
            var config = sp.GetRequiredService<IConfiguration>();
            return new DwpAdapter(loggerFactory, httpClient, config);
        });

        // Register ECS Eligibility Events adapter for forwarding to ECS via Barracuda
        var ecsBaseUrl = configuration["Ecs:EligibilityEvents:BaseUrl"];
        if (!string.IsNullOrEmpty(ecsBaseUrl))
        {
            services.AddHttpClient("EcsEligibilityEvents", client =>
            {
                client.BaseAddress = new Uri(ecsBaseUrl);
                client.Timeout = TimeSpan.FromSeconds(30);

            }).AddPolicyHandler((sp, msg) =>
            {
                var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger("PollyRetry");
                return HttpClientPolicies.GetRetryPolicyWithJitter(logger, "ECS");
            })

            .AddPolicyHandler(HttpClientPolicies.GetCircuitBreakerPolicy());

            services.AddSingleton<IEcsEligibilityEventsAdapter>(sp =>
            {
                var logger = sp.GetRequiredService<ILogger<EcsEligibilityEventsAdapter>>();
                var httpClientFactory = sp.GetRequiredService<IHttpClientFactory>();
                var httpClient = httpClientFactory.CreateClient("EcsEligibilityEvents");
                var config = sp.GetRequiredService<IConfiguration>();
                return new EcsEligibilityEventsAdapter(logger, httpClient, config);
            });
        }

        // Register client certificate validation filter
        services.AddScoped<ClientCertificateValidationFilter>();

        return services;
    }

    public static IServiceCollection AddJwtSettings(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddTransient(provider =>
        {
            var config = provider.GetRequiredService<IConfiguration>();
            var jwtSettings = new JwtSettings();
            config.GetSection("Jwt").Bind(jwtSettings);
            return jwtSettings;
        });

        return services;
    }

    public static IServiceCollection AddAuthorization(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidateAudience = true,
                    ValidateLifetime = true,
                    ValidateIssuerSigningKey = true,
                    ValidIssuer = configuration["Jwt:Issuer"],
                    ValidAudience = configuration["Jwt:Issuer"],
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(configuration["Jwt:Key"]))
                };

                options.Events = new JwtBearerEvents
                {
                    OnForbidden = context =>
                    {
                        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        return Task.CompletedTask;
                    }
                };
            });

        services.AddSingleton<IAuthorizationHandler, RuleRequirementHandler>();
        services.AddAuthorization(options =>
        {
            // API scope-based policies
            options.AddPolicy(PolicyNames.RequireLocalAuthorityScope, policy =>
                policy.RequireAssertion(context =>
                    context.User.HasSingleScope(configuration["Jwt:Scopes:local_authority"] ?? "local_authority")));

            options.AddPolicy(PolicyNames.RequireMultiAcademyTrustScope, policy =>
                policy.RequireAssertion(context =>
                    context.User.HasScopeWithColon(configuration["Jwt:Scopes:multi_academy_trust"] ?? "multi_academy_trust")));

            options.AddPolicy(PolicyNames.RequireLaOrMatScope, policy =>
                policy.RequireAssertion(context =>
                    context.User.HasSingleScope(configuration["Jwt:Scopes:local_authority"] ?? "local_authority") ||
                    context.User.HasScopeWithColon(configuration["Jwt:Scopes:multi_academy_trust"] ?? "multi_academy_trust")));
            options.AddPolicy(PolicyNames.RequireLaOrMatOrSchoolScope, policy =>
                policy.RequireAssertion(context =>
                    context.User.HasSingleScope(configuration["Jwt:Scopes:local_authority"] ?? "local_authority") ||
                    context.User.HasScopeWithColon(configuration["Jwt:Scopes:multi_academy_trust"] ?? "multi_academy_trust") ||
                    context.User.HasScopeWithColon(configuration["Jwt:Scopes:establishment"] ?? "establishment")));
            options.AddPolicy(PolicyNames.RequireCheckScope, policy =>
                policy.RequireAssertion(context =>
                    context.User.HasScope(configuration["Jwt:Scopes:check"] ?? "check")));

            options.AddPolicy(PolicyNames.RequireApplicationScope, policy =>
                policy.RequireAssertion(context =>
                    context.User.HasScope(configuration["Jwt:Scopes:application"] ?? "application")));

            options.AddPolicy(PolicyNames.RequireAdminScope, policy =>
                policy.RequireAssertion(context =>
                    context.User.HasScope(configuration["Jwt:Scopes:admin"] ?? "admin")));

            /* new policies for "bulk_check","establishment","user" and "engine" */
            options.AddPolicy(PolicyNames.RequireBulkCheckScope, policy =>
                policy.RequireAssertion(context =>
                    context.User.HasScope(configuration["Jwt:Scopes:bulk_check"] ?? "bulk_check")));

            options.AddPolicy(PolicyNames.RequireEstablishmentScope, policy =>
                policy.RequireAssertion(context =>
                    context.User.HasScope(configuration["Jwt:Scopes:establishment"] ?? "establishment")));

            options.AddPolicy(PolicyNames.RequireUserScope, policy =>
                policy.RequireAssertion(context =>
                    context.User.HasScope(configuration["Jwt:Scopes:user"] ?? "user")));

            options.AddPolicy(PolicyNames.RequireEngineScope, policy =>
                policy.RequireAssertion(context =>
                    context.User.HasScope(configuration["Jwt:Scopes:engine"] ?? "engine")));

            options.AddPolicy(PolicyNames.RequireNotificationScope, policy =>
                policy.RequireAssertion(context =>
                    context.User.HasScope(configuration["Jwt:Scopes:notification"] ?? "notification")));

            options.AddPolicy(PolicyNames.RequireLaOrAdminScope, policy =>
                policy.RequireAssertion(context =>
                    context.User.HasSingleScope(configuration["Jwt:Scopes:local_authority"] ?? "local_authority") ||
                    context.User.HasScope(configuration["Jwt:Scopes:admin"] ?? "admin")));
            options.AddPolicy(PolicyNames.RequireMatOrAdminScope, policy =>
                policy.RequireAssertion(context =>
                    context.User.HasScopeWithColon(configuration["Jwt:Scopes:multi_academy_trust"] ?? "multi_academy_trust") ||
                    context.User.HasScope(configuration["Jwt:Scopes:admin"] ?? "admin")));

            // User source and role-based policies
            options.AddPolicy(PolicyNames.RequireFreeSchoolMealsAdminPortalSource,
                policy =>
                {
                    policy.Requirements.Add(new RuleRequirement(
                        RuleBuilder.UserType(UserType.FreeSchoolMealsAdmin)
                    ));
                });

            options.AddPolicy(PolicyNames.RequireSupportPortalSource, policy =>
            {
                policy.Requirements.Add(RuleBuilder.UserType(UserType.EligibilityCheckingEngineSupport).Build());
            });

            options.AddPolicy(PolicyNames.RequireChildCareAdminSource, policy =>
            {
                policy.Requirements.Add(RuleBuilder.UserType(UserType.ChildcareAdmin).Build());
            });
            options.AddPolicy(PolicyNames.RequireEstablishmentManagementRole, policy =>
            {
                policy.Requirements.Add(
                    RuleBuilder.Role(UserRoleName.Support_EstablishmentManagement)
                        .Build());
            });

            // Compound authorization rules

            // Allow users to retrieve eligibility code history:
            // - If request is from the Childcare Admin portal they must have LA scope
            // - If request is from the Support portal they must have code management role
            options.AddPolicy(PolicyNames.GetEligibilityCodeHistory, policy =>
            {
                policy.Requirements.Add(
                    RuleBuilder.Or(
                        RuleBuilder.And(
                            RuleBuilder.UserType(UserType.ChildcareAdmin),
                            RuleBuilder.OrganisationType(OrganisationType.local_authority)
                        ),
                        RuleBuilder.And(
                            RuleBuilder.UserType(UserType.EligibilityCheckingEngineSupport),
                            RuleBuilder.Role(UserRoleName.Support_CodeManagement)
                        )
                    )
                    .Build());
            });

            options.AddPolicy(PolicyNames.ManageWorkingFamiliesCorrections, policy =>
            {
                policy.RequireAuthenticatedUser();
                policy.Requirements.Add(
                    RuleBuilder.And(
                        RuleBuilder.UserType(UserType.EligibilityCheckingEngineSupport),
                        RuleBuilder.Role(UserRoleName.Support_CodeManagement)
                    ).Build());
            });

            options.AddPolicy(PolicyNames.RequireUserManagementRole, policy =>
            {
                policy.Requirements.Add(
                    RuleBuilder.And(
                        RuleBuilder.UserType(UserType.EligibilityCheckingEngineSupport),
                        RuleBuilder.Role(UserRoleName.Support_UserManagement)
                    ).Build());
            });
            options.AddPolicy(PolicyNames.RequireEstablishmentManagementRole, policy =>
            {
                policy.Requirements.Add(
                    RuleBuilder.And(
                        RuleBuilder.UserType(UserType.EligibilityCheckingEngineSupport),
                        RuleBuilder.Role(UserRoleName.Support_EstablishmentManagement)
                    ).Build());
            });
        });

        return services;
    }
}
