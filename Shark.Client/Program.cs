using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Mono.Options;
using Shark.Client.Net;
using Shark.Client.Proxy;
using Shark.Constants;
using Shark.Data;
using Shark.Net;
using Shark.Net.Client;
using Shark.Net.Transport;
using Shark.Options;
using Shark.Plugins;
using Shark.Plugins.Configuration;
using Shark.Security.Authentication;
using Shark.Security.Crypto;
using Shark.Utils;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;

namespace Shark.Client
{
    internal class Program
    {
        private static void Main(string[] args)
        {
            string? explicitConfigPath = null;
            bool showHelp = false;
            bool showVersion = false;

            var optionSet = new OptionSet
            {
                { "c|config=", "config file path, default ./config.yml then ${{appRoot}}/config.yml", path =>
                    {
                        if (!string.IsNullOrWhiteSpace(path))
                        {
                            explicitConfigPath = path;
                        }
                    }
                },
                { "h|help", "show this message and exit", h => showHelp = h is not null },
                { "v|version", "show version information and exit", v => showVersion = v is not null }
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

                string appRoot = PathUtils.GetApplicationRoot();
                string configPath = ResolveConfigPath(explicitConfigPath, Directory.GetCurrentDirectory(), appRoot);
                bool isOptional = string.IsNullOrWhiteSpace(explicitConfigPath);
                CreateHostBuilder(args, configPath, appRoot, registerHostedService: true, configOptional: isOptional).Build().Run();
            }
            catch (OptionException e)
            {
                Console.WriteLine(e.Message);
                optionSet.WriteOptionDescriptions(Console.Out);
            }
        }

        internal static string ResolveConfigPath(
            string? explicitPath,
            string? workingDirectory = null,
            string? appRoot = null)
        {
            string resolvedAppRoot = string.IsNullOrEmpty(appRoot)
                ? PathUtils.GetApplicationRoot()
                : appRoot;
            string resolvedWorkingDir = string.IsNullOrEmpty(workingDirectory)
                ? Directory.GetCurrentDirectory()
                : workingDirectory;

            if (!string.IsNullOrWhiteSpace(explicitPath))
            {
                var bootstrapConfig = new ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string?> { ["appRoot"] = resolvedAppRoot })
                    .Build();
                string expanded = PathUtils.ResolvePath(explicitPath, bootstrapConfig);
                return Path.GetFullPath(expanded, resolvedWorkingDir);
            }

            string cwdConfig = Path.Combine(resolvedWorkingDir, "config.yml");
            if (File.Exists(cwdConfig))
            {
                return Path.GetFullPath(cwdConfig);
            }

            return Path.Combine(resolvedAppRoot, "config.yml");
        }

        internal static IHostBuilder CreateHostBuilder(
            string[] args,
            string configPath,
            string? appRoot = null,
            bool registerHostedService = true,
            bool configOptional = true)
        {
            string resolvedAppRoot = string.IsNullOrEmpty(appRoot)
                ? PathUtils.GetApplicationRoot()
                : appRoot;
            string configRoot = Path.GetDirectoryName(configPath) ?? resolvedAppRoot;

            return Host.CreateDefaultBuilder(args)
                .UseContentRoot(resolvedAppRoot)
                .ConfigureAppConfiguration(builder =>
                {
                    builder.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["appRoot"] = resolvedAppRoot,
                        ["configRoot"] = configRoot
                    })
                    .AddYamlFile(configPath, optional: configOptional, reloadOnChange: false);
                })
                .ConfigureServices((context, services) =>
                {
                    ConfigureServices(services, context.Configuration, registerHostedService);
                });
        }

        /// <summary>
        /// Configures all Shark.Client services, options, validators, and plugins.
        /// Exposed internally so integration tests can spin up in-process client instances cleanly.
        /// </summary>
        internal static void ConfigureServices(
            IServiceCollection serviceCollection,
            IConfiguration configuration,
            bool registerHostedService = true)
        {
            ArgumentNullException.ThrowIfNull(serviceCollection);
            ArgumentNullException.ThrowIfNull(configuration);

            int backlog = ParseOptionalInt(configuration["backlog"], SharkDefaults.DefaultBacklog, "backlog");
            LogLevel logLevel = ParseLogLevel(configuration["logLevel"]);
            List<ProxyEndpointRegistration> endpoints = ParseClientEndpoints(configuration);

            // Fail closed immediately on duplicate or overlapping (IP, port) bindings.
            var eagerEndpointValidation = new ProxyEndpointsOptions { Endpoints = endpoints };
            eagerEndpointValidation.Validate();

            int maxLocalConnections = ParseOptionalInt(
                configuration["client:maxConnections"],
                SharkDefaults.DefaultMaxConnections,
                "client:maxConnections");

            ushort remotePort = ParseOptionalUShort(configuration["shark:port"], 12306, "shark:port");
            string remoteAddr = string.IsNullOrWhiteSpace(configuration["shark:host"])
                ? "127.0.0.1"
                : configuration["shark:host"]!.Trim();
            int maxPoolCount = ParseOptionalInt(configuration["shark:max"], 0, "shark:max");

            string transport = string.IsNullOrWhiteSpace(configuration["shark:transport"])
                ? SharkDefaults.DefaultTransportName
                : configuration["shark:transport"]!.Trim();

            int maxWaitSeconds = ParseOptionalInt(
                configuration["shark:maxWaitTime"] ?? configuration["client:maxWaitTime"],
                SharkDefaults.DefaultMaxWaitTime / 1000,
                "shark:maxWaitTime");

            int handshakeTimeoutSeconds = ParseOptionalInt(
                configuration["shark:handshakeTimeout"],
                SharkDefaults.DefaultHandshakeTimeout / 1000,
                "shark:handshakeTimeout");

            string? serverName = configuration["shark:serverName"] ?? configuration["quic:serverName"];
            string? serverCertSha256 = configuration["shark:serverCertSha256"] ?? configuration["quic:serverCertSha256"];
            bool allowSelfSignedCert = ParseOptionalBool(
                configuration["shark:allowSelfSignedCert"] ?? configuration["quic:allowSelfSignedCert"],
                defaultValue: true,
                "shark:allowSelfSignedCert");

            string? pluginRoot = configuration["pluginRoot"];
            if (string.IsNullOrWhiteSpace(pluginRoot))
            {
                string? configRoot = configuration["configRoot"];
                string? configPlugins = string.IsNullOrWhiteSpace(configRoot)
                    ? null
                    : Path.Combine(configRoot, "plugins");

                pluginRoot = configPlugins is not null && Directory.Exists(configPlugins)
                    ? configPlugins
                    : Path.Combine(PathUtils.GetApplicationRoot(), "plugins");
            }

            if (registerHostedService)
            {
                serviceCollection.AddHostedService<Worker>();
            }

            serviceCollection.AddSingleton<IValidateOptions<BindingOptions>, BindingOptionsValidator>();
            serviceCollection.AddSingleton<IValidateOptions<ProxyRemoteOptions>, ProxyRemoteOptionsValidator>();
            serviceCollection.AddSingleton<IValidateOptions<ProxyEndpointsOptions>, ProxyEndpointsOptionsValidator>();

            serviceCollection
                .AddOptions<BindingOptions>()
                .Configure(option =>
                {
                    option.EndPoint = endpoints[0].EndPoint;
                    option.Backlog = backlog;
                    option.Transport = transport;
                    option.MaxConnections = maxLocalConnections;
                    option.MaxWaitTimeSeconds = maxWaitSeconds;
                    option.HandshakeTimeoutSeconds = handshakeTimeoutSeconds;
                })
                .ValidateOnStart();

            serviceCollection
                .AddOptions<ProxyEndpointsOptions>()
                .Configure(options =>
                {
                    options.Endpoints = [.. endpoints];
                })
                .ValidateOnStart();

            serviceCollection
                .AddOptions<ProxyRemoteOptions>()
                .Configure(options =>
                {
                    options.Remote = new HostData
                    {
                        Address = remoteAddr,
                        Port = remotePort,
                        Type = RemoteType.Tcp
                    };
                    options.MaxClientCount = maxPoolCount;
                    options.Transport = transport;
                    options.ServerName = string.IsNullOrWhiteSpace(serverName) ? null : serverName.Trim();
                    options.ServerCertificateSha256 = string.IsNullOrWhiteSpace(serverCertSha256) ? null : serverCertSha256.Trim();
                    options.AllowSelfSignedServerCertificate = allowSelfSignedCert;
                    options.MaxWaitTimeSeconds = maxWaitSeconds;
                    options.HandshakeTimeoutSeconds = handshakeTimeoutSeconds;
                })
                .ValidateOnStart();

            serviceCollection
                .Configure<GenericOptions<ITransport>>(options =>
                {
                    options.Name = transport;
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
                .AddScoped<SharkClient>()
                .AddScoped<ITunnelClient>(sp => sp.GetRequiredService<SharkClient>())
                .AddScoped<ISharkClient>(sp => sp.GetRequiredService<SharkClient>())
                .AddSingleton<IProxyServer>(provider =>
                    ActivatorUtilities.CreateInstance<UnifiedSocketProxyServer>(provider));

            new PluginLoader(pluginRoot).Load(serviceCollection, configuration);
        }

        internal static List<ProxyEndpointRegistration> ParseClientEndpoints(IConfiguration configuration)
        {
            string localAddr = configuration["client:host"] ?? "127.0.0.1";
            if (!OptionsValidationHelper.TryParseBindAddress(localAddr, out IPAddress bindAddress))
            {
                throw new InvalidOperationException($"Invalid client:host bind address '{localAddr}'.");
            }

            ProxyProtocol protocol = ParseProxyProtocol(configuration["client:protocol"], "client:protocol");

            IConfigurationSection portSection = configuration.GetSection("client:port");
            List<IConfigurationSection> portChildren = portSection.GetChildren().ToList();

            if (protocol != ProxyProtocol.Mixed)
            {
                if (portChildren.Count > 0)
                {
                    throw new InvalidOperationException(
                        "Array 'client:port' is only supported when 'client:protocol' is 'Mixed'.");
                }

                ushort port = ParseOptionalUShort(portSection.Value, 1080, "client:port");
                return
                [
                    new ProxyEndpointRegistration
                    {
                        EndPoint = new IPEndPoint(bindAddress, port),
                        Protocol = protocol
                    }
                ];
            }

            // protocol == ProxyProtocol.Mixed
            if (portChildren.Count == 0)
            {
                ushort basePort = ParseOptionalUShort(portSection.Value, 1080, "client:port");
                return ExpandMixedSinglePort(bindAddress, basePort);
            }

            var indexed = new List<(int Index, IConfigurationSection Section)>(portChildren.Count);
            foreach (var child in portChildren)
            {
                if (!int.TryParse(child.Key, NumberStyles.None, CultureInfo.InvariantCulture, out int idx))
                {
                    throw new InvalidOperationException(
                        $"Invalid key '{child.Key}' under 'client:port'; expected a scalar port or YAML array [mixed, socks5, http].");
                }

                if (idx > 2)
                {
                    throw new InvalidOperationException(
                        "Array 'client:port' supports at most 3 elements in order [mixed, socks5, http].");
                }

                if (child.GetChildren().Any())
                {
                    throw new InvalidOperationException(
                        $"Configuration value 'client:port:{idx}' must be a scalar port number or null.");
                }

                indexed.Add((idx, child));
            }

            indexed.Sort((a, b) => a.Index.CompareTo(b.Index));

            // 1-element array [p] behaves identically to scalar port: p -> [p (Mixed), p+1 (Socks5), p+2 (Http)]
            if (indexed.Count == 1 && indexed[0].Index == 0)
            {
                if (string.IsNullOrWhiteSpace(indexed[0].Section.Value))
                {
                    throw new InvalidOperationException(
                        "At least one client proxy port must be specified in 'client:port'.");
                }

                ushort basePort = ParseRequiredUShort(indexed[0].Section.Value, "client:port:0");
                return ExpandMixedSinglePort(bindAddress, basePort);
            }

            var endpoints = new List<ProxyEndpointRegistration>(3);
            foreach (var (idx, section) in indexed)
            {
                if (string.IsNullOrWhiteSpace(section.Value))
                {
                    // Allow ~/null/empty slot in [mixed, socks5, http] array to skip binding that protocol.
                    continue;
                }

                ushort port = ParseRequiredUShort(section.Value, $"client:port:{idx}");
                ProxyProtocol slotProtocol = idx switch
                {
                    0 => ProxyProtocol.Mixed,
                    1 => ProxyProtocol.Socks5,
                    2 => ProxyProtocol.Http,
                    _ => throw new InvalidOperationException(
                        "Array 'client:port' supports at most 3 elements in order [mixed, socks5, http].")
                };

                endpoints.Add(new ProxyEndpointRegistration
                {
                    EndPoint = new IPEndPoint(bindAddress, port),
                    Protocol = slotProtocol
                });
            }

            if (endpoints.Count == 0)
            {
                throw new InvalidOperationException(
                    "At least one client proxy port must be specified in 'client:port'.");
            }

            return endpoints;
        }

        private static List<ProxyEndpointRegistration> ExpandMixedSinglePort(IPAddress bindAddress, ushort basePort)
        {
            if (basePort == 0)
            {
                // Special case for ephemeral OS-assigned test ports: 3 distinct ephemeral listeners.
                return
                [
                    new ProxyEndpointRegistration { EndPoint = new IPEndPoint(bindAddress, 0), Protocol = ProxyProtocol.Mixed },
                    new ProxyEndpointRegistration { EndPoint = new IPEndPoint(bindAddress, 0), Protocol = ProxyProtocol.Socks5 },
                    new ProxyEndpointRegistration { EndPoint = new IPEndPoint(bindAddress, 0), Protocol = ProxyProtocol.Http }
                ];
            }

            if (basePort > ushort.MaxValue - 2)
            {
                throw new InvalidOperationException(
                    $"Configuration value 'client:port'={basePort} is invalid for Mixed single-port expansion; " +
                    $"port must be <= {ushort.MaxValue - 2} so port+1 (Socks5) and port+2 (Http) fit within 0-65535.");
            }

            return
            [
                new ProxyEndpointRegistration { EndPoint = new IPEndPoint(bindAddress, basePort), Protocol = ProxyProtocol.Mixed },
                new ProxyEndpointRegistration { EndPoint = new IPEndPoint(bindAddress, basePort + 1), Protocol = ProxyProtocol.Socks5 },
                new ProxyEndpointRegistration { EndPoint = new IPEndPoint(bindAddress, basePort + 2), Protocol = ProxyProtocol.Http }
            ];
        }

        private static int ParseOptionalInt(string? raw, int defaultValue, string key)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return defaultValue;
            }

            if (int.TryParse(raw.Trim(), out int parsed))
            {
                return parsed;
            }

            throw new InvalidOperationException($"Configuration value '{key}'='{raw}' is not a valid integer.");
        }

        private static ushort ParseOptionalUShort(string? raw, ushort defaultValue, string key)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return defaultValue;
            }

            if (ushort.TryParse(raw.Trim(), out ushort parsed))
            {
                return parsed;
            }

            throw new InvalidOperationException($"Configuration value '{key}'='{raw}' is not a valid port (0-65535).");
        }

        private static ushort ParseRequiredUShort(string? raw, string key)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                throw new InvalidOperationException($"Missing required port configuration '{key}'.");
            }

            if (ushort.TryParse(raw.Trim(), out ushort parsed))
            {
                return parsed;
            }

            throw new InvalidOperationException($"Configuration value '{key}'='{raw}' is not a valid port (0-65535).");
        }

        private static bool ParseOptionalBool(string? raw, bool defaultValue, string key)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return defaultValue;
            }

            if (bool.TryParse(raw.Trim(), out bool parsed))
            {
                return parsed;
            }

            throw new InvalidOperationException($"Configuration value '{key}'='{raw}' is not a valid boolean.");
        }

        private static LogLevel ParseLogLevel(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
#if DEBUG
                return LogLevel.Debug;
#else
                return LogLevel.Information;
#endif
            }

            if (Enum.TryParse<LogLevel>(raw.Trim(), ignoreCase: true, out var parsed) && Enum.IsDefined(parsed))
            {
                return parsed;
            }

            throw new InvalidOperationException($"Invalid logLevel '{raw}'.");
        }

        internal static ProxyProtocol ParseProxyProtocol(string? raw, string key = "client:protocol")
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return ProxyProtocol.Socks5;
            }

            string trimmed = raw.Trim();
            if (trimmed.Equals("Socks", StringComparison.OrdinalIgnoreCase))
            {
                return ProxyProtocol.Socks5;
            }

            if (Enum.TryParse<ProxyProtocol>(trimmed, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed))
            {
                return parsed;
            }

            throw new InvalidOperationException($"Invalid {key} '{raw}'. Supported values: Socks5, Http, Mixed.");
        }
    }
}
