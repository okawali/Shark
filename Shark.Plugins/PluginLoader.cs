using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shark.Constants;
using Shark.DependencyInjection;
using Shark.DependencyInjection.Extensions;
using Shark.Net.Transport;
using Shark.Plugins.Internal;
using Shark.Security.Authentication;
using Shark.Security.Crypto;
using Shark.Utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

namespace Shark.Plugins
{
    public class PluginLoader
    {
        public IList<IPlugin> Plugins { get; }
        public string? SearchPath { get; }

        public PluginLoader(string? searchPath)
        {
            Plugins = [];
            SearchPath = searchPath;
            Plugins.Add(new DefaultPlugin());
        }

        public void Load(IServiceCollection serviceCollection, IConfiguration configuration)
        {
            ArgumentNullException.ThrowIfNull(serviceCollection);
            ArgumentNullException.ThrowIfNull(configuration);

            LoadPlugins(configuration);

            var cipher = serviceCollection.AddNamed<ISymmetricCipher>(
                new NameServiceFactorySettings(ServiceLifetime.Scoped, SharkDefaults.DefaultCipherName, StringComparer.OrdinalIgnoreCase));
            var keyMaterialDeriver = serviceCollection.AddNamed<IKeyMaterialDeriver>(
                new NameServiceFactorySettings(ServiceLifetime.Scoped, SharkDefaults.DefaultKeyDeriverName, StringComparer.OrdinalIgnoreCase));
            var authenticator = serviceCollection.AddNamed<IAuthenticator>(
                new NameServiceFactorySettings(ServiceLifetime.Scoped, SharkDefaults.DefaultAuthenticatorName, StringComparer.OrdinalIgnoreCase));
            var transport = serviceCollection.AddNamed<ITransport>(
                new NameServiceFactorySettings(ServiceLifetime.Scoped, SharkDefaults.DefaultTransportName, StringComparer.OrdinalIgnoreCase));

            foreach (var item in Plugins)
            {
                item.Configure(serviceCollection, configuration, cipher, keyMaterialDeriver, authenticator, transport);
            }

            cipher.Build();
            keyMaterialDeriver.Build();
            authenticator.Build();
            transport.Build();
        }

        private void LoadPlugins(IConfiguration configuration)
        {
            if (string.IsNullOrWhiteSpace(SearchPath))
            {
                return;
            }

            var resolvedPath = PathUtils.ResolvePath(SearchPath, configuration);
            if (string.IsNullOrWhiteSpace(resolvedPath))
            {
                return;
            }

            var fullPath = Path.GetFullPath(resolvedPath);
            if (!Directory.Exists(fullPath))
            {
                return;
            }

            var contexts = new List<PluginLoadContext>();

            foreach (var dir in Directory.GetDirectories(fullPath))
            {
                var dirName = Path.GetFileName(dir);
                var assemblyDll = Path.Join(dir, dirName + ".dll");
                if (File.Exists(assemblyDll))
                {
                    contexts.Add(new PluginLoadContext(assemblyDll));
                }
            }

            foreach (var context in contexts)
            {
                Type[] types;
                try
                {
                    types = context.LoadPluginAssembly().GetTypes();
                }
                catch (ReflectionTypeLoadException ex)
                {
                    var loaderErrors = string.Join(
                        "; ",
                        ex.LoaderExceptions
                            .Where(e => e is not null)
                            .Select(e => e!.Message));
                    throw new InvalidOperationException(
                        $"Failed to inspect plugin assembly '{context.AssemblyPath}': {loaderErrors}",
                        ex);
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException(
                        $"Failed to load plugin assembly '{context.AssemblyPath}': {ex.Message}",
                        ex);
                }

                foreach (var type in types.Where(type => !type.IsAbstract && !type.IsInterface && typeof(IPlugin).IsAssignableFrom(type)))
                {
                    var ctor = type.GetConstructor(
                        BindingFlags.Instance | BindingFlags.Public,
                        binder: null,
                        Type.EmptyTypes,
                        modifiers: null);

                    if (ctor is null)
                    {
                        throw new InvalidOperationException(
                            $"Plugin type '{type.FullName}' in '{context.AssemblyPath}' must declare a public parameterless constructor.");
                    }

                    try
                    {
                        var plugin = (IPlugin)(Activator.CreateInstance(type)
                            ?? throw new InvalidOperationException($"Activator returned null for plugin type '{type.FullName}'."));
                        Plugins.Add(plugin);
                    }
                    catch (Exception ex)
                    {
                        throw new InvalidOperationException(
                            $"Failed to instantiate plugin type '{type.FullName}' from '{context.AssemblyPath}': {ex.Message}",
                            ex);
                    }
                }
            }
        }
    }
}
