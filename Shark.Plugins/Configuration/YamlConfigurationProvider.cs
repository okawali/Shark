using Microsoft.Extensions.Configuration;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Shark.Plugins.Configuration
{
    public sealed class YamlConfigurationProvider : FileConfigurationProvider
    {
        public YamlConfigurationProvider(YamlConfigurationSource source)
            : base(source)
        {
        }

        public override void Load(Stream stream)
        {
            Data = Parse(stream);
        }

        public static IDictionary<string, string?> Parse(Stream stream)
        {
            ArgumentNullException.ThrowIfNull(stream);

            var data = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            using var reader = new StreamReader(stream, leaveOpen: true);

            var yaml = new YamlStream();
            try
            {
                yaml.Load(reader);
            }
            catch (YamlException ex)
            {
                throw new FormatException($"Could not parse the YAML configuration: {ex.Message}", ex);
            }

            if (yaml.Documents.Count == 0 || yaml.Documents[0].RootNode is null)
            {
                return data;
            }

            var context = new Stack<string>();
            VisitNode(yaml.Documents[0].RootNode, context, data);
            return data;
        }

        private static void VisitNode(YamlNode node, Stack<string> context, Dictionary<string, string?> data)
        {
            switch (node)
            {
                case YamlMappingNode mapping:
                    if (mapping.Children.Count == 0 && context.Count > 0)
                    {
                        SetValue(context, null, data);
                        return;
                    }

                    foreach (var entry in mapping.Children)
                    {
                        if (entry.Key is not YamlScalarNode keyNode || string.IsNullOrEmpty(keyNode.Value))
                        {
                            throw new FormatException("YAML configuration mapping keys must be non-empty scalars.");
                        }

                        context.Push(keyNode.Value);
                        VisitNode(entry.Value, context, data);
                        context.Pop();
                    }
                    break;

                case YamlSequenceNode sequence:
                    if (sequence.Children.Count == 0 && context.Count > 0)
                    {
                        SetValue(context, null, data);
                        return;
                    }

                    for (int i = 0; i < sequence.Children.Count; i++)
                    {
                        context.Push(i.ToString(CultureInfo.InvariantCulture));
                        VisitNode(sequence.Children[i], context, data);
                        context.Pop();
                    }
                    break;

                case YamlScalarNode scalar:
                    if (context.Count == 0)
                    {
                        // Top-level empty document / null scalar (e.g. blank or comments-only YAML file)
                        if (IsPlainNull(scalar))
                        {
                            return;
                        }

                        throw new FormatException($"Top-level YAML configuration node must be a mapping, not scalar '{scalar.Value}'.");
                    }

                    string? value = IsPlainNull(scalar) ? null : scalar.Value ?? string.Empty;
                    SetValue(context, value, data);
                    break;

                default:
                    throw new FormatException($"Unsupported YAML node type '{node.GetType().Name}'.");
            }
        }

        private static bool IsPlainNull(YamlScalarNode scalar)
        {
            if (scalar.Style != ScalarStyle.Plain)
            {
                return false;
            }

            return scalar.Value is null or "" or "~" or "null" or "Null" or "NULL";
        }

        private static void SetValue(Stack<string> context, string? value, Dictionary<string, string?> data)
        {
            var segments = context.ToArray();
            Array.Reverse(segments);
            string key = ConfigurationPath.Combine(segments);

            if (data.ContainsKey(key))
            {
                throw new FormatException($"A duplicate configuration key '{key}' was found in the YAML document.");
            }

            data[key] = value;
        }
    }
}
