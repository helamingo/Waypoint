using System.Text.Json;

namespace Waypoint;

/// <summary>The crafter's saved items, in %LOCALAPPDATA%\Waypoint\crafted-items.json beside the settings: Waypoint's own
/// file, never in the checkout. The item model itself is shared with Waypoint Web in Launcher.Core.</summary>
static class CraftedItems
{
    internal static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public const string DefaultFile = "crafted-items.json";
    public const string UniqueFile = "unique-crafted-items.json";
    public const string GemFile = "gem-crafted-items.json";

    static string File(string fileName) => Path.Combine(Settings.Home, fileName);

    /// <summary>The saved items of a file, with <paramref name="problem"/> saying what went wrong with it (worded for the player; a
    /// window tells them in a dialog when it opens), or null when it read fine. See <see cref="LoadFrom"/>.</summary>
    public static List<CraftedItem> Load(string fileName, out string? problem) => LoadFrom(File(fileName), out problem);

    /// <summary>The items of a file; none when it is missing. A file that cannot be read is not dropped silently: a text file that
    /// is not a list of items (a JSON <c>null</c> is not one either) is copied beside it (to <c>.bad</c>, or <c>.bad2</c> and on when
    /// one is there: an earlier copy is never overwritten, and a copy with the same content is not made again) before the next save
    /// replaces it, and <paramref name="problem"/> says what happened, also when the copy or the reading itself failed.</summary>
    internal static List<CraftedItem> LoadFrom(string file, out string? problem)
    {
        problem = null;
        // The file is read once: the copy kept of an unreadable file holds the bytes that were found unreadable, not a valid save another
        // window wrote between two reads.
        byte[] bytes = [];
        try
        {
            if (!System.IO.File.Exists(file)) return [];
            bytes = System.IO.File.ReadAllBytes(file);
            // Decoded as File.ReadAllText does: a byte order mark (Notepad, Windows PowerShell 5.1) picks the encoding, else UTF-8.
            using var reader = new StreamReader(new MemoryStream(bytes), System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return Sanitized(JsonSerializer.Deserialize<List<CraftedItem>>(reader.ReadToEnd(), Json) ?? throw new JsonException("null"));
        }
        catch (JsonException)
        {
            try
            {
                string kept = KeepCopy(file, bytes);
                problem = L.Text("The saved list could not be read, so it starts empty. The unreadable file is kept as {0}.", kept);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                problem = L.Text("The saved list could not be read and a copy of the file could not be kept: the next save replaces it.");
            }
            return [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            problem = L.Text("The saved list could not be read ({0}): the next save replaces it.", e.Message);
            return [];
        }
    }

    /// <summary>Copies the file to the first free <c>.bad</c>, <c>.bad2</c> … name, or returns the one that already holds the same
    /// bytes (opening the crafter again without saving makes no more copies). The copy is created exclusively, so two windows opening
    /// at once never write into one name.</summary>
    static string KeepCopy(string file, byte[] bytes)
    {
        for (int n = 1; ; n++)
        {
            string kept = n == 1 ? file + ".bad" : file + ".bad" + n;
            // A folder of that name is taken too: the next name.
            if (System.IO.Directory.Exists(kept)) continue;
            if (!System.IO.File.Exists(kept))
            {
                try
                {
                    using var copy = new FileStream(kept, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                    copy.Write(bytes);
                    return kept;
                }
                catch (IOException) when (System.IO.File.Exists(kept) || System.IO.Directory.Exists(kept))
                {
                    // Another window took the name just now: look at it below (a folder that appeared in between is not a copy).
                    if (System.IO.Directory.Exists(kept)) continue;
                }
            }
            if (HoldsBytes(kept, bytes)) return kept;
        }
    }

    /// <summary>Whether a kept copy holds these bytes. A copy another window has just created may still be filling, so one that is
    /// shorter is looked at again for a moment before it counts as different.</summary>
    static bool HoldsBytes(string kept, byte[] bytes)
    {
        for (int attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                // Shared with a writer: the other window may still have it open.
                using var stream = new FileStream(kept, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                // A longer file is not these bytes: it is not read, so an unrelated big file of that name costs nothing.
                if (stream.Length > bytes.Length) return false;
                var held = new byte[stream.Length];
                stream.ReadExactly(held);
                if (held.AsSpan().SequenceEqual(bytes)) return true;
                if (held.Length >= bytes.Length) return false;
            }
            catch (IOException) { /* in use just now: look again */ }
            catch (UnauthorizedAccessException) { return false; }
            Thread.Sleep(20);
        }
        return false;
    }

    /// <summary>A hand-edited file may hold nulls: those entries go, and an item's null lists and texts become empty.</summary>
    internal static List<CraftedItem> Sanitized(List<CraftedItem>? items)
    {
        var kept = (items ?? []).OfType<CraftedItem>().ToList();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in kept)
        {
            item.States = [.. (item.States ?? []).OfType<string>()];
            item.Label ??= "";
            item.Base ??= "";
            // A hand-edited entry without a key, or with another's, would collide with it when saved or deleted.
            if (string.IsNullOrWhiteSpace(item.Key) || !keys.Add(item.Key)) keys.Add(item.Key = Guid.NewGuid().ToString("N"));
            item.Mods = [.. (item.Mods ?? []).OfType<CraftedMod>()];
        }
        return kept;
    }

    public static void Save(IEnumerable<CraftedItem> items, string fileName = DefaultFile)
    {
        string file = File(fileName);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string temp = file + ".tmp";
        System.IO.File.WriteAllText(temp, JsonSerializer.Serialize(items.ToList(), Json));
        System.IO.File.Move(temp, file, overwrite: true);
    }
}
