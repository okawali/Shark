using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Mono.Options;
using Shark.Constants;
using Shark.Net.Server;
using Shark.Net.Transport;
using Shark.Options;
using Shark.Plugins;
using Shark.Plugins.Configuration;
using Shark.Security.Authentication;
using Shark.Security.Crypto;
using Shark.Server.Net.Internal;
using Shark.Utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Reflection;

namespace Shark.Server
{
    internal class Program
    {
        private static void Main(string[] args)
        {
            string? explicitConfig = null;
            var showHelp = false;
            var showVersion = false;

            var optionSet = new OptionSet()
            {
                { "c|config=", "config file path, default ./config.yml then ${{appRoot}}/config.yml", path =>
                    {
                        if (!string.IsNullOrWhiteSpace(path))
                        {
                            explicitConfig = path;
                        }
                    }
                },
                { "h|help", "show this message and exit", h => showHelp = h != null },
                { "v|version", "show version information and exit", v => showVersion = v != null },
            };

            try
            {
                optionSet.Parse(args);
                if (showVersion)
                {
                    var assembly = typeof(Program).Assembly;
                    var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                        ?? assembly.GetName().Version?.ToString()
                        ?? "unknown";
                    var metadataIndex = version.IndexOf('+');
                    Console.WriteLine(metadataIndex >= 0 ? version[..metadataIndex] : version);
                    return;
                }

                if (showHelp)
                {
                    optionSet.WriteOptionDescriptions(Console.Out);
                    return;
                }

                CreateHostBuilder(args, explicitConfig).Build().Run();
            }
            catch (OptionException e)
            {
                Console.WriteLine(e.Message);
                optionSet.WriteOptionDescriptions(Console.Out);
            }
        }

        internal static string ResolveConfigPath(
            string? explicitConfigPath,
            string? workingDirectory = null,
            string? appRoot = null)
        {
            string resolvedAppRoot = string.IsNullOrEmpty(appRoot) ? PathUtils.GetApplicationRoot() : appRoot;
            if (!string.IsNullOrWhiteSpace(explicitConfigPath))
            {
                return Path.GetFullPath(explicitConfigPath);
            }

            string cwd = string.IsNullOrEmpty(workingDirectory) ? Directory.GetCurrentDirectory() : workingDirectory;
            string cwdConfig = Path.Combine(cwd, "config.yml");
            if (File.Exists(cwdConfig))
            {
                return cwdConfig;
            }

            return Path.Combine(resolvedAppRoot, "config.yml");
        }

        internal static IHostBuilder CreateHostBuilder(
            string[] args,
            string? explicitConfigPath = null,
            string? workingDirectory = null,
            string? appRoot = null)
        {
            string resolvedAppRoot = string.IsNullOrEmpty(appRoot) ? PathUtils.GetApplicationRoot() : appRoot;
            string configPath = ResolveConfigPath(explicitConfigPath, workingDirectory, resolvedAppRoot);
            string configRoot = Path.GetDirectoryName(configPath) ?? resolvedAppRoot;
            bool isOptional = string.IsNullOrWhiteSpace(explicitConfigPath);

            return Host.CreateDefaultBuilder(args)
                .UseContentRoot(resolvedAppRoot)
                .ConfigureAppConfiguration(builder =>
                {
                    builder.AddInMemoryCollection(new Dictionary<string, string?>()
                    {
                        ["appRoot"] = resolvedAppRoot,
                        ["configRoot"] = configRoot
                    })
                    .AddYamlFile(configPath, optional: isOptional, reloadOnChange: false);
                })
                .ConfigureServices((context, serviceCollection) =>
                {
                    ConfigureServices(serviceCollection, context.Configuration, resolvedAppRoot);
                });
        }

        internal static void ConfigureServices(
            IServiceCollection serviceCollection,
            IConfiguration configuration,
            string? appRoot = null)
        {
            ArgumentNullException.ThrowIfNull(serviceCollection);
            ArgumentNullException.ThrowIfNull(configuration);

            string resolvedAppRoot = string.IsNullOrEmpty(appRoot) ? PathUtils.GetApplicationRoot() : appRoot;

            var configErrors = new List<string>();

            // Backlog (default 512, never SocketOptionName.MaxConnections)
            int backlog = SharkDefaults.DefaultBacklog;
            string? backlogRaw = configuration["backlog"];
            if (!string.IsNullOrWhiteSpace(backlogRaw))
            {
                if (!int.TryParse(backlogRaw, out backlog))
                {
                    configErrors.Add($"Invalid backlog value '{backlogRaw}'.");
                    backlog = SharkDefaults.DefaultBacklog;
                }
            }

            // Port (default 12306)
            ushort port = 12306;
            string? portRaw = configuration["shark:port"];
            if (!string.IsNullOrWhiteSpace(portRaw))
            {
                if (!ushort.TryParse(portRaw, out port))
                {
                    configErrors.Add($"Invalid shark:port value '{portRaw}'.");
                    port = 12306;
                }
            }

            // Bind host (supports localhost, *, IPv4, IPv6)
            string? hostRaw = configuration["shark:host"];
            if (!OptionsValidationHelper.TryParseBindAddress(hostRaw, out IPAddress bindAddress))
            {
                configErrors.Add($"Invalid shark:host bind address '{hostRaw}'.");
                bindAddress = IPAddress.Loopback;
            }

            // Transport plugin name (default "tcp")
            string? transportRaw = configuration["shark:transport"];
            string transportName = string.IsNullOrWhiteSpace(transportRaw)
                ? SharkDefaults.DefaultTransportName
                : transportRaw.Trim();

            // Optional TLS certificate path, separate PEM key path & password (resolved with PathUtils)
            string? certPathRaw = !string.IsNullOrWhiteSpace(configuration["shark:certPath"])
                ? configuration["shark:certPath"]
                : configuration["quic:certPath"];
            string? certPath = string.IsNullOrWhiteSpace(certPathRaw)
                ? null
                : PathUtils.ResolvePath(certPathRaw.Trim(), configuration);

            string? keyPathRaw = !string.IsNullOrWhiteSpace(configuration["shark:keyPath"])
                ? configuration["shark:keyPath"]
                : configuration["quic:keyPath"];
            string? keyPath = string.IsNullOrWhiteSpace(keyPathRaw)
                ? null
                : PathUtils.ResolvePath(keyPathRaw.Trim(), configuration);

            string? certPassword = !string.IsNullOrEmpty(configuration["shark:certPassword"])
                ? configuration["shark:certPassword"]
                : configuration["quic:certPassword"];
            if (string.IsNullOrEmpty(certPassword))
            {
                certPassword = null;
            }

            // Max concurrent connections (default SharkDefaults.DefaultMaxConnections; 0 = unlimited)
            int maxConnections = SharkDefaults.DefaultMaxConnections;
            string? maxRaw = configuration["shark:max"];
            if (!string.IsNullOrWhiteSpace(maxRaw))
            {
                if (!int.TryParse(maxRaw, out maxConnections))
                {
                    configErrors.Add($"Invalid shark:max value '{maxRaw}'.");
                    maxConnections = SharkDefaults.DefaultMaxConnections;
                }
            }

            // Timeouts (supports both *Seconds and legacy short names)
            int maxWaitTimeSeconds = ParsePositiveOrFallback(
                configuration["shark:maxWaitTimeSeconds"] ?? configuration["shark:maxWaitTime"],
                SharkDefaults.DefaultMaxWaitTime / 1000,
                "shark:maxWaitTimeSeconds",
                configErrors);

            int handshakeTimeoutSeconds = ParsePositiveOrFallback(
                configuration["shark:handshakeTimeoutSeconds"] ?? configuration["shark:handshakeTimeout"],
                SharkDefaults.DefaultHandshakeTimeout / 1000,
                "shark:handshakeTimeoutSeconds",
                configErrors);

            int connectTimeoutSeconds = ParsePositiveOrFallback(
                configuration["shark:connectTimeoutSeconds"] ?? configuration["shark:connectTimeout"],
                SharkDefaults.DefaultConnectTimeout / 1000,
                "shark:connectTimeoutSeconds",
                configErrors);

            if (!Enum.TryParse<LogLevel>(configuration["logLevel"], ignoreCase: true, out var logLevel))
            {
#if DEBUG
                logLevel = LogLevel.Debug;
#else
                logLevel = LogLevel.Information;
#endif
            }

            var pluginRoot = configuration["pluginRoot"];
            if (string.IsNullOrWhiteSpace(pluginRoot))
            {
                string? configRoot = configuration["configRoot"];
                string? configPlugins = string.IsNullOrWhiteSpace(configRoot)
                    ? null
                    : Path.Combine(configRoot, "plugins");

                pluginRoot = configPlugins is not null && Directory.Exists(configPlugins)
                    ? configPlugins
                    : Path.Combine(resolvedAppRoot, "plugins");
            }

            serviceCollection.AddSingleton<IValidateOptions<BindingOptions>, BindingOptionsValidator>();
            var bindingBuilder = serviceCollection
                .AddHostedService<Worker>()
                .AddOptions<BindingOptions>()
                .Configure(option =>
                {
                    option.EndPoint = new IPEndPoint(bindAddress, port);
                    option.Backlog = backlog;
                    option.Transport = transportName;
                    option.CertificatePath = certPath;
                    option.CertificateKeyPath = keyPath;
                    option.CertificatePassword = certPassword;
                    option.MaxConnections = maxConnections;
                    option.MaxWaitTimeSeconds = maxWaitTimeSeconds;
                    option.HandshakeTimeoutSeconds = handshakeTimeoutSeconds;
                    option.ConnectTimeoutSeconds = connectTimeoutSeconds;
                });

            if (configErrors.Count > 0)
            {
                var capturedErrors = string.Join("; ", configErrors);
                bindingBuilder.Validate(_ => false, capturedErrors);
            }

            bindingBuilder.ValidateOnStart();

            serviceCollection
                .Configure<GenericOptions<ITransport>>(options =>
                {
                    options.Name = transportName;
                })
                .Configure<GenericOptions<ISymmetricCipher>>(options =>
                {
                    options.Name = configuration["shark:crypto"];
                })
                .Configure<GenericOptions<IKeyMaterialDeriver>>(options =>
                {
                    options.Name = configuration["shark:keygen"];
                })
                .Configure<GenericOptions<IAuthenticator>>(options =>
                {
                    options.Name = configuration["shark:auth"];
                })
                .AddLogging(builder =>
                {
                    builder.ClearProviders();
                    builder.AddConsole();
                    builder.SetMinimumLevel(logLevel);
                })
                .AddTransient<ISharkServer, DefaultSharkServer>();

            new PluginLoader(pluginRoot).Load(serviceCollection, configuration);
        }

        private static int ParsePositiveOrFallback(
            string? rawValue,
            int defaultValue,
            string keyName,
            List<string> errors)
        {
            if (string.IsNullOrWhiteSpace(rawValue))
            {
                return defaultValue;
            }

            if (!int.TryParse(rawValue, out int parsed))
            {
                errors.Add($"Invalid {keyName} value '{rawValue}'.");
                return defaultValue;
            }

            return parsed;
        }
    }
}
