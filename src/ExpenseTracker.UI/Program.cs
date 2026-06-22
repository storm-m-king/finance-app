using Avalonia;
using Avalonia.ReactiveUI;
using ExpenseTracker.Infrastructure.Api;
using ExpenseTracker.Infrastructure.Configuration;
using ExpenseTracker.Infrastructure.Logging;
using ExpenseTracker.Infrastructure.Persistence;
using ExpenseTracker.Infrastructure.Persistence.Repositories;
using ExpenseTracker.Infrastructure.Persistence.Seed;
using ExpenseTracker.Infrastructure.Platform;
using ExpenseTracker.Infrastructure.Security;
using ExpenseTracker.Services;
using ExpenseTracker.Services.Contracts;
using ExpenseTracker.Services.Services.FingerPrint;
using ExpenseTracker.Services.Services.Import;
using ExpenseTracker.Services.Services.Import.Profiles;
using ExpenseTracker.Services.Services.Transaction;
using ExpenseTracker.UI.Features.Categories;
using ExpenseTracker.UI.Features.Import.ImportView;
using ExpenseTracker.UI.Features.Import.PreviewView;
using ExpenseTracker.UI.Features.Rules;
using ExpenseTracker.UI.Features.Transactions;
using ExpenseTracker.UI.Features.Dashboard;
using ExpenseTracker.UI.Shell;
using Microsoft.Extensions.DependencyInjection;
using System.Runtime.InteropServices;

namespace ExpenseTracker.UI;

/// <summary>
/// Application entry point and composition root.
/// Responsible for configuring dependency injection, executing startup
/// initialization tasks, and launching the Avalonia desktop application.
/// </summary>
internal static class Program
{
    public static IServiceProvider Services { get; private set; } = null!;

    /// <summary>
    /// Configures the Avalonia application builder.
    /// This method is required by Avalonia tooling and the visual designer.
    /// </summary>
    /// <returns>A configured <see cref="AppBuilder"/> instance.</returns>
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace()
            .UseReactiveUI();

    /// <summary>
    /// Application entry point.
    /// Performs all non-UI startup work before starting the Avalonia UI lifetime.
    /// Avalonia APIs must not be invoked before the desktop lifetime begins.
    /// </summary>
    /// <param name="args">Command-line arguments.</param>
    [STAThread]
    public static async Task Main(string[] args)
    {
        // Prevent multiple instances from corrupting the shared SQLite database.
        using var mutex = new Mutex(true, "ExpenseTracker_SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            // Another instance is already running.
            return;
        }

        // Initialize the SQLCipher provider before any SQLite usage.
        SQLitePCL.Batteries_V2.Init();

        // Create and configure the dependency injection container.
        var services = new ServiceCollection();
        Services = ConfigureServices(services);

        // Initialize logging as early as possible so all startup activity is captured.
        var appLogger = Services.GetRequiredService<IAppLogger>();
        appLogger.Initialize();
        appLogger.Info("===================== Application started =====================");
        appLogger.Info(AppPaths.GetConfigurationSummary());

        // Ensure the local SQLite database schema exists.
        appLogger.Trace("db.schema.apply", () =>
        {
            var initializer = Services.GetRequiredService<DbInitializer>();
            initializer.Initialize();
        });

        // Seed the database with default/system data.
        appLogger.Trace("db.seed", () =>
        {
            var seeder = Services.GetRequiredService<SystemSeeder>();
            seeder.Seed();
        });
        
        // Initialize the ImportProfileRegistry with all known import profiles.
        var importProfileRepository = Services.GetRequiredService<IImportProfileRepository>();
        var profiles = await importProfileRepository.GetAllAsync();
        Services.GetRequiredService<IImportProfileRegistry>()
            .InitializeRegistry(profiles);

        // Start the local query API for the embedded copilot terminal.
        var queryServer = Services.GetRequiredService<QueryServer>();
        queryServer.Start();

        // Start the Avalonia desktop application.
        // This call blocks until the application exits.
        appLogger.Trace("app.run", () =>
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        });

        queryServer.Dispose();
    }

    /// <summary>
    /// Registers application services and builds the dependency injection container.
    /// This method defines service lifetimes and enables container validation.
    /// </summary>
    /// <param name="services">The service collection to populate.</param>
    /// <returns>A configured <see cref="ServiceProvider"/> instance.</returns>
    private static ServiceProvider ConfigureServices(IServiceCollection services)
    {
        // Core infrastructure services shared for the lifetime of the application.
        services.AddSingleton<IAppLogger, AppLogger>();
        services.AddSingleton<ISqliteConnectionFactory, SqliteConnectionFactory>();
        services.AddSingleton<IImportProfileResolver, ImportProfileResolver>();
        services.AddSingleton<IImportProfileRegistry, ImportProfileRegistry>();

        // Key management (platform-specific encryption key storage).
        if (OperatingSystem.IsWindows())
            services.AddSingleton<IKeyManager, WindowsKeyManager>();
        else if (OperatingSystem.IsMacOS())
            services.AddSingleton<IKeyManager, MacKeyManager>();
        else
            services.AddSingleton<IKeyManager, LinuxKeyManager>();

        // Platform-specific services (strategy pattern)
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            services.AddSingleton<IPlatformService, WindowsPlatformService>();
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            services.AddSingleton<IPlatformService, MacPlatformService>();
        else
            services.AddSingleton<IPlatformService, LinuxPlatformService>();

        // Services 
        services.AddSingleton<IImportService, ImportService>();
        services.AddSingleton<IFingerprintService, Sha256FingerprintService>();
        services.AddSingleton<ICategoryService, CategoryService>();
        services.AddSingleton<IRuleService, RuleService>();
        services.AddSingleton<ITransactionService, TransactionService>();
        
        // Repositories
        services.AddSingleton<IAccountRepository, AccountRepository>();
        services.AddSingleton<IImportProfileRepository, ImportProfileRepository>();
        services.AddSingleton<ICategoryRepository, CategoryRepository>();
        services.AddSingleton<IRuleRepository, RuleRepository>();
        services.AddSingleton<ITransactionRepository, TransactionRepository>();

        // Terminal session (singleton — survives navigation between screens)
        services.AddSingleton<TerminalSession>();
        
        // Local query API for embedded copilot terminal.
        services.AddSingleton<QueryServer>();
        

        // Short-lived startup helpers used during application initialization.
        services.AddTransient<DbInitializer>();
        services.AddTransient<SystemSeeder>();
        
        // Frontend View Models
        services.AddTransient<MainWindow>();

        services.AddTransient<Func<Action<string, string>, ImportViewModel>>(sp =>
            onContinue => new ImportViewModel(
                importService: sp.GetRequiredService<IImportService>(),
                onContinueToPreview: onContinue));

        services.AddTransient<Func<string, string, Action, Action<int>, PreviewImportViewModel>>(sp =>
            (path, profileKey, onBack, onImport) =>
                new PreviewImportViewModel(
                    importService: sp.GetRequiredService<IImportService>(),
                    transactionService: sp.GetRequiredService<ITransactionService>(),
                    categoryService: sp.GetRequiredService<ICategoryService>(),
                    ruleService: sp.GetRequiredService<IRuleService>(),
                    selectedFilePath: path,
                    mappingProfile: profileKey,
                    onBack: onBack,
                    onImport: onImport));
        
        services.AddTransient<MainWindowViewModel>();

        services.AddTransient<Func<CategoriesViewModel>>(sp =>
            () => new CategoriesViewModel(
                sp.GetRequiredService<IAppLogger>(),
                sp.GetRequiredService<ICategoryService>(),
                sp.GetRequiredService<ITransactionService>()
            )
        );

        services.AddTransient<Func<RulesViewModel>>(sp =>
            () => new RulesViewModel(
                sp.GetRequiredService<IRuleService>(),
                sp.GetRequiredService<ICategoryService>(),
                sp.GetRequiredService<IAppLogger>()
            )
        );

        services.AddTransient<Func<TransactionsViewModel>>(sp =>
            () => new TransactionsViewModel(
                sp.GetRequiredService<ITransactionService>(),
                sp.GetRequiredService<ICategoryService>(),
                sp.GetRequiredService<IAccountRepository>()
            )
        );

        services.AddTransient<Func<Action?, DashboardViewModel>>(sp =>
            navigateToNeedsReview => new DashboardViewModel(
                sp.GetRequiredService<ITransactionService>(),
                navigateToNeedsReview
            )
        );

        // Enable validation to fail fast on DI misconfiguration.
        var options = new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true
        };

        return services.BuildServiceProvider(options);
    }
}