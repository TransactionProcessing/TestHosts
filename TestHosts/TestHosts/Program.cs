
using CoreWCF;
using CoreWCF.Channels;
using CoreWCF.Configuration;
using CoreWCF.Description;
using HealthChecks.UI.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using NLog;
using NLog.Web;
using Sentry.Extensibility;
using TransactionProcessing.Shared.EntityFramework;
using TransactionProcessing.Shared.Extensions;
using TransactionProcessing.Shared.General;
using TransactionProcessing.Shared.Logger.TennantContext;
using TransactionProcessing.Shared.Middleware;
using TransactionProcessing.UnionResults;
using TransactionProcessing.UnionResults.AspNetCore;
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HealthMonitoring.Client;
using System.Net.Http;
using TestHosts;
using TestHosts.AgencyBanking.Database;
using TestHosts.AgencyBanking.Endpoints;
using TestHosts.AgencyBanking.Services;
using TestHosts.Common;
using TestHosts.Database.PataPawa;
using TestHosts.Database.TestBank;
using TestHosts.Endpoints;
using TestHosts.SoapServices;
using TransactionProcessing.CertificateDefaults;
using TransactionProcessing.ConfigurationService;
using ILogger = Microsoft.Extensions.Logging.ILogger;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

try {

    WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory });
    builder.Services.AddUnionResults(options => options.Map(ErrorType.Failure, StatusCodes.Status400BadRequest));

    // ----------------------------------------------------------------------
    // Load custom hosting configuration (your existing hosting.json setup)
    // ----------------------------------------------------------------------
    FileInfo fi = new FileInfo(System.Reflection.Assembly.GetExecutingAssembly().Location);
    bool isIntegrationTest = builder.Environment.IsEnvironment("IntegrationTest");
    // Now get the values from the config
    IReadOnlySet<IConfigurationProvider> trackedProviders = builder.Configuration.TrackConfigurationProviders(configuration =>
    {
        configuration.AddConfigurationService(options => {
            string? configServiceUrl = Environment.GetEnvironmentVariable("CONFIG_SERVICE_URL");
            string baseAddress = string.IsNullOrWhiteSpace(configServiceUrl)
                ? configuration["ConfigurationHost:BaseAddress"]!
                : configServiceUrl;
            options.BaseAddress = new Uri(baseAddress);
            options.ServiceId = configuration["ConfigurationHost:ServiceId"]!;
            options.ApiKey = configuration["ConfigurationHost:ApiKey"]!;

            if (isIntegrationTest) {
                options.HttpClient = new HttpClient(new HttpClientHandler {
                                                                              ServerCertificateCustomValidationCallback = (message, cert, chain, errors) => true
                                                                          });
            }
        });

        configuration.AddInMemoryCollection(new Dictionary<string, string?> {
                                                                                ["HealthMonitoring:Service:Version"] =
                                                                                    Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "0.0.0.0"
                                                                            });

        // Add any other sources you want the endpoint to include here.

    });
    builder.Configuration.AddEnvironmentVariables();

    ConfigurationReader.Initialise(builder.Configuration);
    // ----------------------------------------------------------------------
    // Configure Windows Service mode
    // ----------------------------------------------------------------------
    if (WindowsServiceHelpers.IsWindowsService())
        builder.Host.UseWindowsService();

    builder.WebHost.ConfigureTransactionProcessingHttps();
    builder.WebHost.ConfigureKestrel(options =>
    {
        options.AllowSynchronousIO = true;
        options.ListenAnyIP(9000, listenOptions => listenOptions.UseHttps());
    });

    // ----------------------------------------------------------------------
    // Configure Sentry
    // ----------------------------------------------------------------------
    var sentrySection = ConfigurationReader.GetValueOrDefault("SentryConfiguration", "Dsn", "N/A");
    if (sentrySection != "N/A") {
        // Replace the condition below if you intended to only enable Sentry in certain environments.
        if (builder.Environment.IsDevelopment() == false) {
            builder.WebHost.UseSentry(o => {
                o.Dsn = sentrySection;
                o.SendDefaultPii = true;
                o.MaxRequestBodySize = RequestSize.Always;
                o.CaptureBlockingCalls = ConfigurationReader.GetValueOrDefault("SentryConfiguration", "CaptureBlockingCalls", false);
                o.IncludeActivityData = ConfigurationReader.GetValueOrDefault("SentryConfiguration", "IncludeActivityData", false);
                o.Release = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown";
            });
        }
    }

    // ----------------------------------------------------------------------
    // Configure NLog
    // ----------------------------------------------------------------------
    string nlogConfigFilename = "nlog.config";
    if (builder.Environment.IsDevelopment()) {
        String devFile = Path.Combine(builder.Environment.ContentRootPath, "nlog.development.config");
        if (File.Exists(devFile))
            nlogConfigFilename = "nlog.development.config";
    }

    LogManager.Setup().LoadConfigurationFromFile(Path.Combine(builder.Environment.ContentRootPath, nlogConfigFilename));
    builder.Logging.ClearProviders();
    builder.Host.UseNLog();

    // ----------------------------------------------------------------------
    // Add application and framework services
    // ----------------------------------------------------------------------
    builder.Services.AddControllers().AddNewtonsoftJson(options => {
        options.SerializerSettings.ReferenceLoopHandling = ReferenceLoopHandling.Ignore;
        options.SerializerSettings.TypeNameHandling = TypeNameHandling.None;
        options.SerializerSettings.Formatting = Formatting.Indented;
        options.SerializerSettings.DateTimeZoneHandling = DateTimeZoneHandling.Utc;
        options.SerializerSettings.ContractResolver = new CamelCasePropertyNamesContractResolver();
    });
    builder.Services.AddHealthChecks().AddSqlServer(connectionString: ConfigurationReader.GetConnectionString("HealthCheck"), healthQuery: "SELECT 1;", name: "Read Model Server", failureStatus: HealthStatus.Degraded, tags: new[] { "db", "sql", "sqlserver" });
    
    builder.Services.AddServiceModelServices().AddServiceModelMetadata();

    builder.Services.AddSingleton(typeof(IDbContextResolver<>), typeof(DbContextResolver<>));
    if (builder.Environment.IsEnvironment("IntegrationTest") || builder.Configuration.GetValue<Boolean>("ServiceOptions:UseInMemoryDatabase") == true) {
        builder.Services.AddDbContext<TestBankContext>(builder => builder.UseInMemoryDatabase(Constants.TestBankReadModelConfig));
        builder.Services.AddDbContext<PataPawaContext>(builder => builder.UseInMemoryDatabase(Constants.PataPawaReadModelConfig));
        builder.Services.AddDbContext<AgencyBankingDbContext>(builder => builder.UseInMemoryDatabase(Constants.AgencyBankingReadModelConfig));

    }
    else {
        String testBankConnectionString = ConfigurationReader.GetConnectionString(Constants.TestBankReadModelConfig);
        builder.Services.AddDbContext<TestBankContext>(builder => builder.UseSqlServer(testBankConnectionString));

        String pataPawaConnectionString = ConfigurationReader.GetConnectionString(Constants.PataPawaReadModelConfig);
        builder.Services.AddDbContext<PataPawaContext>(builder => builder.UseSqlServer(pataPawaConnectionString));

        String agencyBankingConnectionString = ConfigurationReader.GetConnectionString(Constants.AgencyBankingReadModelConfig);
        builder.Services.AddDbContext<AgencyBankingDbContext>(builder => builder.UseSqlServer(agencyBankingConnectionString));
    }

    builder.Services.AddScoped<TenantContext>(x => new TenantContext());
    builder.Services.AddSingleton<PataPawaPostPayService>();
    // Agency banking core services
    builder.Services.AddScoped<IFloatService, FloatService>();
    builder.Services.AddScoped<ILedgerService, LedgerService>();
    builder.Services.AddScoped<INotificationService, NotificationService>();
    builder.Services.AddScoped<IAuditService, AuditService>();
    builder.Services.AddScoped<ISettlementService, SettlementService>();
    builder.Services.AddScoped<ITransactionService, TransactionService>();
    // Add your background hosted service
    builder.Services.AddHostedService<PendingPrePaymentProcessor>(provider => {
        IDbContextResolver<PataPawaContext> contextResolver = provider.GetRequiredService<IDbContextResolver<PataPawaContext>>();
        return new PendingPrePaymentProcessor(contextResolver);
    });

    // Database initialization will now be handled by a hosted service
    builder.Services.AddHostedService<DatabaseInitializerHostedService>();

    builder.Services.AddScoped<TenantContext>(x => new TenantContext());
    builder.Services.AddSingleton<PataPawaPostPayService>();
    builder.Services.AddMvc();

    // Add authorization services so AuthorizationMiddleware can be constructed
    builder.Services.AddAuthorization();

    builder.Services.AddServiceModelServices().AddServiceModelMetadata();
    builder.Services.AddSingleton<IServiceBehavior, UseRequestHeadersForMetadataAddressBehavior>();
    builder.Services.AddSingleton<IServiceBehavior, CorrelationIdBehavior>();


    bool logRequests = ConfigurationReader.GetValueOrDefault<Boolean>("MiddlewareLogging", "LogRequests", true);
    bool logResponses = ConfigurationReader.GetValueOrDefault<Boolean>("MiddlewareLogging", "LogResponses", true);
    LogLevel middlewareLogLevel = ConfigurationReader.GetValueOrDefault<LogLevel>("MiddlewareLogging", "MiddlewareLogLevel", LogLevel.Warning);

    RequestResponseMiddlewareLoggingConfig config = new RequestResponseMiddlewareLoggingConfig(middlewareLogLevel, logRequests, logResponses);

    builder.Services.AddSingleton(config);
    builder.Services.AddHealthMonitoringRegistration(builder.Configuration);
    
    // ----------------------------------------------------------------------
    // Build the app
    // ----------------------------------------------------------------------
    WebApplication app = builder.Build();

    // Create a scoped logger and assign it
    using (IServiceScope scope = app.Services.CreateScope()) {
        TransactionProcessing.Shared.Logger.Logger.Initialise(NLog.LogManager.GetLogger("AppStartup"), "testhosts");
    }

    // ----------------------------------------------------------------------
    // Middleware pipeline
    // ----------------------------------------------------------------------
    if (app.Environment.IsDevelopment()) {
        app.UseDeveloperExceptionPage();
    }

    // Custom middleware
    app.UseMiddleware<TenantMiddleware>();
    app.UseAgencyBankingRequestLogging();
    app.AddRequestResponseLogging();
    app.AddExceptionHandler();

    app.UseRouting();

    // Authorization middleware requires AddAuthorization() to be registered above
    app.UseAuthorization();

    // ----------------------------------------------------------------------
    // Endpoints
    // ----------------------------------------------------------------------
    app.MapControllers();

    // Map PataPawa minimal API endpoints implemented in PataPawaPrePaidEndpoints
    //app.MapPataPawaPrepayEndpoints();
    // Map developer minimal API endpoints
    //app.MapPataPawaDeveloperEndpoints();

    // Agency Banking
    app.MapStaticQueryEndpoints();
    app.MapAgencyBankingSystemSetupEndpoints();
    app.MapAgencyBankingAccountEndpoints();
    app.MapAgencyBankingAuthenticationEndpoints();
    app.MapAgencyBankingTransactionEndpoints();


    app.MapConfigurationEndpoint(trackedProviders);
    app.MapHealthChecks("health", new HealthCheckOptions { Predicate = _ => true, ResponseWriter = TransactionProcessing.Shared.HealthChecks.HealthCheckMiddleware.WriteResponse });

    app.MapHealthChecks("healthui", new HealthCheckOptions { Predicate = _ => true, ResponseWriter = UIResponseWriter.WriteHealthCheckUIResponse });

    // ----------------------------------------------------------------------
    // CoreWCF setup
    // ----------------------------------------------------------------------
    app.UseServiceModel(builder => { builder.AddService<PataPawaPostPayService>(options => { options.DebugBehavior.IncludeExceptionDetailInFaults = true; }).AddServiceEndpoint<PataPawaPostPayService, IPataPawaPostPayService>(new BasicHttpBinding(BasicHttpSecurityMode.Transport), "/PataPawaPostPayService/basichttp"); });

    ServiceMetadataBehavior metadataBehavior = app.Services.GetRequiredService<ServiceMetadataBehavior>();
    metadataBehavior.HttpsGetEnabled = true;
    
    // ----------------------------------------------------------------------
    // Start the application
    // ----------------------------------------------------------------------
    app.Run();

    TransactionProcessing.Shared.Logger.Logger.LogWarning("Application started successfully");
}
catch (Exception ex) {
    Console.WriteLine(ex);
    TransactionProcessing.Shared.Logger.Logger.LogError("Application stopped due to exception", ex);
    throw;
}
finally {
    LogManager.Shutdown();
}


public static class Constants {
    public static readonly String PataPawaReadModelConfig = "PataPawaReadModel";
    public static readonly String TestBankReadModelConfig = "TestBankReadModel";
    public static readonly String AgencyBankingReadModelConfig = "AgencyBankingReadModel";
}

