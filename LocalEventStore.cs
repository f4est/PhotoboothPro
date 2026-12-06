using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace UnifiedPhotoBooth
{
    internal sealed class LocalEventStore
    {
        private static readonly object Sync = new object();
        private readonly string _path;
        private readonly bool _importLegacy;

        public LocalEventStore(string directory = null)
        {
            _importLegacy = directory == null;
            _path = Path.Combine(directory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UnifiedPhotoBooth"), "events.json");
        }

        public Dictionary<string, string> Load()
        {
            lock (Sync)
            {
                try
                {
                    if (File.Exists(_path)) return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(_path)) ?? new Dictionary<string, string>();
                }
                catch (IOException) { }
                catch (JsonException) { }
                var events = new Dictionary<string, string>();
                if (_importLegacy)
                    foreach (var path in new[] { Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "offline_events.txt"), Path.Combine(Environment.CurrentDirectory, "offline_events.txt") }.Distinct())
                        if (File.Exists(path))
                            foreach (string line in File.ReadLines(path))
                            {
                                var parts = line.Split('|');
                                if (parts.Length == 2 && !string.IsNullOrWhiteSpace(parts[0])) events[parts[0]] = parts[1];
                            }
                return events;
            }
        }

        public void Remember(IDictionary<string, string> events)
        {
            lock (Sync)
            {
                var saved = Load();
                foreach (var item in events) saved[item.Key] = item.Value;
                Directory.CreateDirectory(Path.GetDirectoryName(_path));
                File.WriteAllText(_path + ".tmp", JsonSerializer.Serialize(saved));
                File.Move(_path + ".tmp", _path, true);
            }
        }
    }
}
