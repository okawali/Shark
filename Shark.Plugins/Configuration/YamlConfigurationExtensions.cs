using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using System;
using System.IO;

namespace Shark.Plugins.Configuration
{
    public static class YamlConfigurationExtensions
    {
        public static IConfigurationBuilder AddYamlFile(this IConfigurationBuilder builder, string path)
            => AddYamlFile(builder, provider: null, path: path, optional: false, reloadOnChange: false);

        public static IConfigurationBuilder AddYamlFile(this IConfigurationBuilder builder, string path, bool optional)
            => AddYamlFile(builder, provider: null, path: path, optional: optional, reloadOnChange: false);

        public static IConfigurationBuilder AddYamlFile(this IConfigurationBuilder builder, string path, bool optional, bool reloadOnChange)
            => AddYamlFile(builder, provider: null, path: path, optional: optional, reloadOnChange: reloadOnChange);

        public static IConfigurationBuilder AddYamlFile(
            this IConfigurationBuilder builder,
            IFileProvider? provider,
            string path,
            bool optional,
            bool reloadOnChange)
        {
            ArgumentNullException.ThrowIfNull(builder);
            ArgumentException.ThrowIfNullOrEmpty(path);

            return builder.AddYamlFile(s =>
            {
                s.FileProvider = provider;
                s.Path = path;
                s.Optional = optional;
                s.ReloadOnChange = reloadOnChange;
                s.ResolveFileProvider();
            });
        }

        public static IConfigurationBuilder AddYamlFile(
            this IConfigurationBuilder builder,
            Action<YamlConfigurationSource>? configureSource)
        {
            ArgumentNullException.ThrowIfNull(builder);
            return builder.Add(configureSource);
        }

        public static IConfigurationBuilder AddSharkYamlFile(
            this IConfigurationBuilder builder,
            string path,
            bool optional = false,
            bool reloadOnChange = false)
            => AddYamlFile(builder, provider: null, path: path, optional: optional, reloadOnChange: reloadOnChange);

        public static IConfigurationBuilder AddYamlStream(this IConfigurationBuilder builder, Stream stream)
        {
            ArgumentNullException.ThrowIfNull(builder);
            ArgumentNullException.ThrowIfNull(stream);

            return builder.Add(new YamlStreamConfigurationSource(stream));
        }

        private sealed class YamlStreamConfigurationSource(Stream stream) : IConfigurationSource
        {
            public IConfigurationProvider Build(IConfigurationBuilder builder)
                => new YamlStreamConfigurationProvider(stream);
        }

        private sealed class YamlStreamConfigurationProvider(Stream stream) : ConfigurationProvider
        {
            public override void Load()
            {
                Data = YamlConfigurationProvider.Parse(stream);
            }
        }
    }
}
