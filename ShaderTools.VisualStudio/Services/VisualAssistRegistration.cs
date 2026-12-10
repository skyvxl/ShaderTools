#nullable enable
using Microsoft.Win32;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace ShaderTools.VisualStudio.Services
{
#if NET
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
#endif
    internal static class VisualAssistRegistration
    {
        private const string Marker = "ShaderToolsRegistration";
        private const string Pending = "ShaderToolsPendingRegistration";
        internal const string ProfilePrefix = @"Software\Whole Tomato\Visual Assist X\VaNet";
        private const string Types = "CustomContentTypes";
        private const string Extensions = "ExtPlainText";
        private const string Restriction = "RestrictVaToPrimaryFileTypes";

        internal static bool IsEnabled(RegistryKey? key) => ReadPending(key)?.Enabled ?? key?.GetValue(Marker) != null;

        // A null choice resumes an interrupted request or repairs an older registration.
        internal static void Schedule(RegistryKey key, bool? choice, string[] types, string[] extensions, Action startWorker)
        {
            WithLock(key, () =>
            {
                var request = ReadPending(key);
                if (choice.HasValue)
                {
                    if (choice.Value)
                    {
                        ReadList(key, Types);
                        ReadList(key, Extensions);
                        ReadRestriction(key);
                    }
                    request = new Request { Enabled = choice.Value, Types = types, Extensions = extensions };
                }
                else if (request == null)
                {
                    if (key.GetValue(Marker) == null ||
                        (ReadRestriction(key) == 0 && ContainsAll(key, Types, types) && ContainsAll(key, Extensions, extensions)))
                        return;
                    request = new Request { Enabled = true, Types = types, Extensions = extensions };
                }

                // Launch before recording a new choice so a launch failure leaves the previous choice intact.
                startWorker();
                key.SetValue(Pending, JsonConvert.SerializeObject(request));
            });
        }

        internal static void ApplyPending(RegistryKey key)
        {
            WithLock(key, () =>
            {
                var request = ReadPending(key);
                if (request == null)
                    return;

                var state = key.GetValue(Marker) is string json ? JsonConvert.DeserializeObject<Registration>(json)
                    ?? throw new InvalidDataException("The saved Visual Assist registration could not be read.") : null;

                if (request.Enabled)
                {
                    var types = new ListChange(ReadList(key, Types), requested: request.Types);
                    var extensions = new ListChange(ReadList(key, Extensions), requested: request.Extensions);
                    byte? restriction = ReadRestriction(key);
                    // Keep the original rollback data when repairing a partial write or an older build.
                    if (state == null)
                    {
                        state = new Registration { ContentTypes = types, FileExtensions = extensions, PreviousRestriction = restriction };
                        key.SetValue(Marker, JsonConvert.SerializeObject(state));
                    }
                    types.Apply(key, Types);
                    extensions.Apply(key, Extensions);
                    if (restriction != 0)
                        key.SetValue(Restriction, new byte[] { 0 }, RegistryValueKind.Binary);
                }
                else
                    state?.Undo(key);

                // Keep the pending choice on failure. The next VS session can retry it.
                key.DeleteValue(Pending, false);
            });
        }

        private static bool ContainsAll(RegistryKey key, string name, string[] entries)
        {
            var value = ReadList(key, name) ?? "";
            return value.EndsWith(";", StringComparison.Ordinal) &&
                !entries.Except(value.Split(';').Select(s => s.Trim()), StringComparer.OrdinalIgnoreCase).Any();
        }

        private sealed class Request
        {
            public bool Enabled { get; set; }
            public string[] Types { get; set; } = Array.Empty<string>();
            public string[] Extensions { get; set; } = Array.Empty<string>();
        }

        private static Request? ReadPending(RegistryKey? key) => key?.GetValue(Pending) is string json
            ? JsonConvert.DeserializeObject<Request>(json) ?? throw new InvalidDataException("Invalid pending Visual Assist settings.")
            : null;

        private static void WithLock(RegistryKey key, Action action)
        {
            // VA shares this key across instances of the same Visual Studio major version.
            using var mutex = new Mutex(false, @"Local\ShaderTools.VisualAssist." + key.Name.Split('\\').Last());
            try
            {
                if (!mutex.WaitOne(TimeSpan.FromSeconds(1)))
                    throw new IOException("Another instance is changing Visual Assist settings. Try again.");
            }
            catch (AbandonedMutexException) { /* The exiting instance released the mutex to this thread. */ }

            try
            {
                action();
            }
            finally { mutex.ReleaseMutex(); }
        }

        private static string? ReadList(RegistryKey key, string name)
        {
            if (key.GetValue(name) == null)
                return null;
            if (key.GetValueKind(name) != RegistryValueKind.String)
                throw new InvalidDataException("Unexpected Visual Assist setting format for " + name + ".");
            return (string)key.GetValue(name)!;
        }

        private static byte? ReadRestriction(RegistryKey key) => key.GetValue(Restriction) switch
        {
            null => null,
            byte[] bytes when bytes.Length == 1 && bytes[0] <= 1 => bytes[0],
            _ => throw new InvalidDataException("Unexpected Visual Assist setting format for " + Restriction + ".")
        };

        private sealed class Registration
        {
            public ListChange ContentTypes { get; set; } = null!;
            public ListChange FileExtensions { get; set; } = null!;
            public byte? PreviousRestriction { get; set; }

            internal void Undo(RegistryKey key)
            {
                ContentTypes.Undo(key, Types);
                FileExtensions.Undo(key, Extensions);
                if (PreviousRestriction != 0 && key.GetValue(Restriction) is byte[] { Length: 1 } current && current[0] == 0)
                {
                    if (PreviousRestriction.HasValue)
                        key.SetValue(Restriction, new[] { PreviousRestriction.Value }, RegistryValueKind.Binary);
                    else
                        key.DeleteValue(Restriction, false);
                }
                key.DeleteValue(Marker, false);
            }
        }

        private sealed class ListChange
        {
            public string? Original { get; }
            public string[] Added { get; }

            [JsonConstructor]
            public ListChange(string? original, string[] added)
            {
                Original = original;
                Added = added;
            }

            internal ListChange(string? original, IEnumerable<string> requested)
                : this(original, requested.Except((original ?? "").Split(';').Select(s => s.Trim()),
                    StringComparer.OrdinalIgnoreCase).ToArray()) { }

            private string Updated => string.Join(";", new[] { (Original ?? "").TrimEnd(';') }
                .Concat(Added).Where(s => s.Length > 0)) + ";";

            internal void Apply(RegistryKey key, string name)
            {
                if (Updated != Original)
                    key.SetValue(name, Updated);
            }

            internal void Undo(RegistryKey key, string name)
            {
                string? current = ReadList(key, name);
                if (current == null || current == Original)
                    return;
                if (current == Updated)
                {
                    if (Original == null) key.DeleteValue(name, false);
                    else key.SetValue(name, Original);
                    return;
                }
                // Keep edits made in VA or by another extension since registration.
                var owned = new HashSet<string>(Added, StringComparer.OrdinalIgnoreCase);
                string remaining = string.Join(";", current.Split(';').Where(s => !owned.Remove(s.Trim())));
                if (remaining != current)
                    key.SetValue(name, remaining);
            }
        }
    }
}
