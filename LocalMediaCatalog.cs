using System;
using System.IO;
using System.Text.Json;

namespace UnifiedPhotoBooth
{
    internal static class LocalMediaCatalog
    {
        public static void Remember(string filePath, string eventId)
        {
            if (string.IsNullOrWhiteSpace(eventId)) return;
            File.WriteAllText(filePath + ".event.json", JsonSerializer.Serialize(eventId));
        }

        public static bool MatchesEvent(string filePath, string eventId)
        {
            if (string.IsNullOrEmpty(eventId)) return true;
            try
            {
                string metadata = filePath + ".event.json";
                return File.Exists(metadata) && JsonSerializer.Deserialize<string>(File.ReadAllText(metadata)) == eventId;
            }
            catch (IOException) { return false; }
            catch (JsonException) { return false; }
        }

        public static bool IsLocalEvent(string eventId) => eventId != null &&
            (eventId.StartsWith("local_", StringComparison.Ordinal) || Guid.TryParse(eventId, out _));
    }
}
