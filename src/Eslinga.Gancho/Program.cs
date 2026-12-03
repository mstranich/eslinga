using Eslinga.Core.Configuration;
using Eslinga.Core.Docker;
using Eslinga.Core.Engine;
using Eslinga.Core.Ipc;
using Eslinga.Core.Logging;
using Eslinga.Core.Networking;
using Eslinga.Core.Processes;
using Eslinga.Core.Security;

namespace Eslinga.Gancho;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        ParseArgs(args, out bool isStartup, out string? explicitConfigPath);

        string instanceId = UserPipeSecurity.GetDefaultUserInstanceId();
        (Mutex mutex, _, bool ownsMutex) = UserPipeSecurity.AcquireUserMutex("Eslinga.Gancho", instanceId);
        using (mutex)
        {
            if (!ownsMutex)
            {
                // Another Gancho instance is already active for this user.
                return 0;
            }

            try
            {
                ConfigLocations locations = PathResolver.ResolveConfigLocations(explicitConfigPath);
                ConfigStore configStore = new();
                ConfigLoadResult configResult = configStore.LoadOrDefault(locations.ConfigPath, locations.DefaultConfigPath);

                using EslingaLogger logger = new([new RotatingFileLogSink(configResult.Paths.Logs)]);
                ProcessRunner processRunner = new();
                WslManager wsl = new(processRunner);
                VhdxManager vhdx = new(wsl, processRunner);
                HostNetworkResolver networkResolver = new(wsl);
                EnvironmentVariableService envService = new();
                ElevationService elevation = new();
                FirewallManager firewall = new(logger);
                LegacyLanCleanup legacyCleanup = new(processRunner, firewall, logger);
                ScheduledTaskService scheduledTask = new(processRunner, wsl, elevation, logger);

                IDockerApiClient CreateDockerClient(ConfigLoadResult cfg)
                {
                    DockerClientOptions options = DockerClientOptions.FromConfig(cfg.Config, cfg.Paths);
                    return new DockerApiClient(options);
                }

                ILanExposureCoordinator CreateLanCoordinator(LanExposureConfig lanCfg, IDockerApiClient docker)
                    => new LanExposureCoordinator(
                        lanCfg,
                        docker,
                        firewall,
                        new HostNetworkMonitor(),
                        legacyCleanup,
                        logger: logger,
                        udpTargetAddressResolver: ct => wsl.GetDistroIpv4AddressAsync(configResult.Config.DistributionName, ct));

                ILanExposureBridge lanBridge = new NativeLanExposureBridge(legacyCleanup, coordinator: null, logger: logger);
                LifecycleService lifecycle = new(wsl, vhdx, networkResolver, envService, lanBridge, processRunner, logger);
                MaintenanceService maintenance = new(wsl, vhdx, lifecycle, scheduledTask, lanBridge, envService, logger);
                CertificateService certificates = new(wsl, processRunner, elevation);
                HttpAlpineReleaseClient alpineClient = new();
                InstallService installService = new(
                    configStore,
                    wsl,
                    vhdx,
                    certificates,
                    envService,
                    scheduledTask,
                    lifecycle,
                    alpineClient,
                    processRunner,
                    elevation,
                    logger);

                await using GanchoHost host = new(
                    configResult,
                    configStore,
                    elevation,
                    lifecycle,
                    scheduledTask,
                    maintenance,
                    legacyCleanup,
                    CreateDockerClient,
                    CreateLanCoordinator,
                    logger,
                    installService: installService);

                using CancellationTokenSource cts = new();
                Console.CancelKeyPress += (_, e) =>
                {
                    e.Cancel = true;
                    cts.Cancel();
                };
                AppDomain.CurrentDomain.ProcessExit += (_, _) => cts.Cancel();

                await host.RunAsync(isStartup, cts.Token).ConfigureAwait(false);
                return 0;
            }
            finally
            {
                try { mutex.ReleaseMutex(); } catch { }
            }
        }
    }

    internal static void ParseArgs(string[] args, out bool isStartup, out string? configPath)
    {
        isStartup = false;
        configPath = null;

        for (int i = 0; i < args.Length; i++)
        {
            string token = args[i];
            if (string.Equals(token, "--startup", StringComparison.OrdinalIgnoreCase))
            {
                isStartup = true;
            }
            else if ((string.Equals(token, "--config", StringComparison.OrdinalIgnoreCase) ||
                      string.Equals(token, "-Config", StringComparison.OrdinalIgnoreCase)) &&
                     i + 1 < args.Length)
            {
                configPath = args[++i];
            }
        }
    }
}
