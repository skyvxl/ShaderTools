using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace ShaderTools.Bridge;

internal sealed class PreambleWatcher : IDisposable
{
    private readonly List<FileSystemWatcher> watchers = new List<FileSystemWatcher>();
    private readonly Timer delay;

    public PreambleWatcher(IEnumerable<string> paths, Action changed, Action<string> log)
    {
        delay = new Timer(_ => changed(), null, Timeout.Infinite, Timeout.Infinite);
        foreach (string path in paths) { Watch(path, log); }
    }

    private void Watch(string path, Action<string> log)
    {
        string entry = path;
        string? directory = Path.GetDirectoryName(entry);
        while (directory != null && !Directory.Exists(directory))
        {
            entry = directory;
            directory = Path.GetDirectoryName(entry);
        }
        if (directory == null) { return; }

        string name = Path.GetFileName(entry);
        FileSystemWatcher? watcher = null;
        try
        {
            watcher = new FileSystemWatcher(directory)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.DirectoryName,
            };
            watcher.Changed += OnChanged;
            watcher.Created += OnChanged;
            watcher.Deleted += OnChanged;
            watcher.Renamed += OnChanged;
            watcher.Error += (_, _) => QueueReload();
            watcher.EnableRaisingEvents = true;
            watchers.Add(watcher);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            watcher?.Dispose();
            log("Cannot watch shader preamble '" + path + "': " + ex.Message);
        }

        void OnChanged(object _, FileSystemEventArgs change)
        {
            if (string.Equals(change.Name, name, StringComparison.OrdinalIgnoreCase) ||
                change is RenamedEventArgs rename && string.Equals(rename.OldName, name, StringComparison.OrdinalIgnoreCase))
            {
                QueueReload();
            }
        }
    }

    private void QueueReload()
    {
        try { delay.Change(250, Timeout.Infinite); }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        foreach (var watcher in watchers) { watcher.Dispose(); }
        delay.Dispose();
    }
}
