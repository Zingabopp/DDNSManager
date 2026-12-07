using DDNSManager.Lib;
using DDNSManager.Lib.Configuration;
using DDNSManager.Lib.DomainServices;
using DDNSManager.Lib.Services;
using System.Text.Json;

namespace DDNSManager.Service
{
    public class Worker : BackgroundService
    {
        /// <summary>
        /// Shortest time between runs, so a zero or tiny interval can't hammer the DNS provider's API.
        /// </summary>
        private static readonly TimeSpan MinimumInterval = TimeSpan.FromMinutes(1);

        private readonly ILogger<Worker> _logger;
        private readonly DDNSServiceFactory _factory;
        private readonly IHostApplicationLifetime _lifetime;
        private ManagerSettings _settings;
        private readonly IIPCheckService _iPCheckService;
        private readonly string Name;
        public Worker(ILogger<Worker> logger, DDNSServiceFactory serviceFactory, IHostApplicationLifetime lifetime,
            ManagerSettings settings, IIPCheckService iPCheckService)
        {
            _logger = logger;
            _factory = serviceFactory;
            _lifetime = lifetime;
            _settings = settings;
            _iPCheckService = iPCheckService;
            Version? version = GetType().Assembly.GetName().Version;
            Name = $"DDNS Manager v{version?.Major}.{version?.Minor}.{version?.Build}";
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try
            {
                await RunAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Normal shutdown.
            }
            catch (Exception ex)
            {
                // Errors for a single profile are handled in the loop; reaching here means the loop itself broke.
                // Exit with a failure code so the service manager (SCM / systemd) can restart the service.
                _logger.LogCritical(new EventId(3, "Fatal"), ex, "DDNS Manager stopped because of an unexpected error.");
                Environment.ExitCode = 1;
                _lifetime.StopApplication();
            }
        }

        private async Task RunAsync(CancellationToken stoppingToken)
        {
            string? settingsPath = _settings.SettingsPath;
            _logger.LogInformation(new EventId(2, "Starting"), "DDNS Manager starting, using config at {SettingsPath}.", settingsPath);
            while (!stoppingToken.IsCancellationRequested)
            {
                await ReloadSettingsAsync(settingsPath, stoppingToken).ConfigureAwait(false);

                Result<string, ProblemDetails> ipResponse = await _iPCheckService.GetCurrentIPAsync(stoppingToken).ConfigureAwait(false);
                if (ipResponse.IsError)
                {
                    _logger.LogWarning(new EventId(1, "Started"), "{Name} running, unable to get current IP ({Problem}), enabled profiles: {EnabledProfiles}.",
                        Name, ipResponse.Error, _settings.EnabledProfiles);
                }
                else
                {
                    _logger.LogInformation(new EventId(1, "Started"), "{Name} running, current IP: {CurrentIp}, enabled profiles: {EnabledProfiles}.",
                        Name, ipResponse.Value, _settings.EnabledProfiles);
                }

                foreach (IServiceSettings serviceSetting in _settings.ServiceSettings.Where(s => s.Enabled))
                {
                    try
                    {
                        await UpdateProfileAsync(serviceSetting, stoppingToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        // One failing profile (network blip, bad credentials, API outage) must not stop the others
                        // or the service; it is retried on the next run.
                        _logger.LogError(new EventId(2003, "UpdateFailed"), ex, "Update for '{Name}' failed, will retry on the next run: {ErrorMessage}",
                            serviceSetting.Name, ex.Message);
                    }
                }

                TimeSpan interval = _settings.Interval.ToTimeSpan();
                if (interval < MinimumInterval)
                {
                    _logger.LogWarning("Configured interval {Interval} is shorter than the minimum, using {MinimumInterval}.", interval, MinimumInterval);
                    interval = MinimumInterval;
                }
                _logger.LogDebug("Sleeping for {Interval}", interval);
                await Task.Delay(interval, stoppingToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Re-reads the settings file. The file is only ever read here, never written back, so edits
        /// (including ones with a typo that fail to parse) are never overwritten by the service.
        /// </summary>
        private async Task ReloadSettingsAsync(string? settingsPath, CancellationToken stoppingToken)
        {
            if (!File.Exists(settingsPath))
                return;
            try
            {
                await using FileStream file = File.OpenRead(settingsPath);
                ManagerSettings? newSettings = await JsonSerializer
                    .DeserializeAsync<ManagerSettings>(file, Utilities.DefaultJsonOptions, stoppingToken)
                    .ConfigureAwait(false);
                if (newSettings != null)
                {
                    _settings = newSettings;
                    _settings.SettingsPath = settingsPath;
                }
                else
                {
                    _logger.LogWarning(new EventId(2001, "SettingsException"),
                        "Error reading settings file at '{SettingsPath}': Deserialized to null. Keeping the previous settings.", settingsPath);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(new EventId(2001, "SettingsException"),
                    "Error reading settings file at '{SettingsPath}': {ErrorMessage}. Keeping the previous settings.", settingsPath, ex.Message);
            }
        }

        private async Task UpdateProfileAsync(IServiceSettings serviceSetting, CancellationToken stoppingToken)
        {
            _logger.LogDebug("Starting update for '{Name}'", serviceSetting.Name);
            if (!serviceSetting.IsValid())
            {
                _logger.LogWarning("Configuration for '{Name}' is invalid, skipping.", serviceSetting.Name);
                return;
            }
            IDDNSService service = _factory.GetService(serviceSetting.ServiceId, serviceSetting);
            DomainMatchResult matchResult = await service.CheckDomainAsync(stoppingToken).ConfigureAwait(false);
            switch (matchResult)
            {
                case DomainMatchResult.Match:
                    _logger.LogDebug("Update not required for '{Name}'", serviceSetting.Name);
                    return;
                case DomainMatchResult.Inconclusive:
                    _logger.LogWarning("Could not determine whether '{Hostname}' needs an update, skipping.", serviceSetting.Hostname);
                    return;
                case DomainMatchResult.HostNotFound when !serviceSetting.AllowCreate:
                    _logger.LogWarning("A record for '{Hostname}' was not found and AllowCreate is off, skipping.", serviceSetting.Hostname);
                    return;
            }

            string requestType = matchResult == DomainMatchResult.HostNotFound ? "Create" : "Update";
            _logger.LogDebug("Sending {RequestType} request for {Name}...", requestType, serviceSetting.Name);
            IRequestResult result = await service.SendRequestAsync(stoppingToken).ConfigureAwait(false);
            if (result.Status == ResultStatus.Completed)
            {
                _logger.LogInformation("{RequestType} completed successfully for {Name}", requestType, serviceSetting.Name);
            }
            else
            {
                _logger.LogWarning("Failed to {RequestType} DNS record {Hostname}: {Message}", requestType, serviceSetting.Hostname, result.Message);
            }
            await Task.Delay(2000, stoppingToken).ConfigureAwait(false);
        }
    }
}
