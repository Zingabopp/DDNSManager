using CommandLine;
using DDNSManager.Lib;
using DDNSManager.Lib.Configuration;
using System.Reflection;
using System.Text.Json;

namespace DDNSManager.Service;

public class Program
{
    public static async Task Main(string[] args)
    {
        IHost host = Host.CreateDefaultBuilder(args)
            .UseWindowsService(options =>
            {
                options.ServiceName = "DDNS Manager";
            })
            .UseSystemd()
            .ConfigureServices(services =>
            {
                services.AddLogging();
                services.AddSingleton<CommandLineOptions>(p => GetCommandLineOptions(p, args));
                services.AddTransient<ManagerSettings>(GetManagerSettings);
                services.AddSingleton<HttpClient>(GetHttpClient);
                services.AddDDNSCore();
                services.AddSingleton<DDNSServiceFactory>();
                services.AddHostedService<Worker>();
                services.AddMemoryCache();
            })
            .ConfigureLogging((hostBuilderContext, logging) =>
            {
                logging.ClearProviders();
                logging.AddConsole();
#if WINDOWS
                    logging.AddEventLog(s =>
                    {
                        s.LogName = "Application";
                        s.SourceName = "DDNS Manager";
                    });
#endif
                logging.AddFileLogger(options =>
                {
                    hostBuilderContext.Configuration.GetSection("Logging").GetSection("FileLogger").GetSection("Options").Bind(options);
                });

                logging.SetMinimumLevel(LogLevel.Debug);
            })
            .Build();
        try
        {
            // Environment.ExitCode is left as set during the run (the Worker sets it to 1 on a fatal error),
            // so a failure ends the process with a non-zero code and the service manager can restart it.
            await host.RunAsync();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            Environment.ExitCode = 1;
        }
    }

    private static HttpClient GetHttpClient(IServiceProvider _)
    {
        HttpClient? client = new HttpClient();
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"DDNSManager/{Assembly.GetExecutingAssembly().GetName().Version}");
        return client;
    }

    private static CommandLineOptions GetCommandLineOptions(IServiceProvider _, string[] args)
    {
        CommandLineOptions options = null!;
        Parser.Default.ParseArguments<CommandLineOptions>(args)
        .WithParsed(o =>
        {
            options = o;
        });
        return options;
    }

    private static ManagerSettings GetManagerSettings(IServiceProvider p)
    {
        ILogger<ManagerSettings>? logger = p.GetRequiredService<ILogger<ManagerSettings>>();
        CommandLineOptions? args = p.GetRequiredService<CommandLineOptions>();
        string settingsPath = args.SettingsPath!;
        try
        {
            if (string.IsNullOrWhiteSpace(settingsPath))
                throw new ArgumentException("No settings path specified (use command line arg '-c <PATH>')");
            settingsPath = Path.GetFullPath(settingsPath);
            string? directoryName = Path.GetDirectoryName(settingsPath);

            if (File.Exists(settingsPath))
            {
                ManagerSettings settings = new ManagerSettings() { SettingsPath = settingsPath };
                if (logger.IsEnabled(LogLevel.Debug))
                {
                    logger.LogDebug("Read settings file from '{SettingsPath}' with {EnabledProfiles} enabled profiles.", settingsPath, settings.EnabledProfiles);
                }
                return settings;
            }
            else if (Directory.Exists(directoryName))
            {
                ManagerSettings settings = new ManagerSettings() { SettingsPath = settingsPath };
                try
                {
                    PopulateSettings(settings);
                    File.WriteAllText(settingsPath, JsonSerializer.Serialize(settings, Utilities.DefaultJsonOptions));
                    logger.LogWarning("Settings file at '{SettingsPath}' did not exist and was created", settingsPath);
                }
                catch (Exception ex)
                {
                    logger.LogError("Settings file at '{SettingsPath}' did not exist and could not be created: {ErrorMessage}", settingsPath, ex.Message);
                }
                return settings;
            }
            else
                throw new ArgumentException($"Settings file path is not in a valid directory: '{settingsPath}'");
        }
        catch (Exception ex)
        {
            logger.LogError(new EventId(2002, "SettingsException"), "Error reading settings from '{SettingsPath}': {ErrorMessage}", settingsPath, ex.Message);
            throw;
        }
    }

    private static void PopulateSettings(ManagerSettings settings)
    {
        if (settings == null)
            return;
        foreach (string? serviceId in DefaultServiceRegistration.RegisteredServices)
        {
            settings.ServiceSettings.Add(DefaultServiceRegistration.CreateSettingsForServiceId(serviceId));
        }
    }
}

