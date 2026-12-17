using System.Collections.Specialized;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace GhostDeck.Agent;

/// <summary>
/// Translations: built-in files next to the UI (Ui\lang) plus the user's own files in the
/// data folder (lang). English is the master: it defines the keys and is the fallback.
/// </summary>
public sealed partial class LanguageStore
{
    public const string Master = "en";
    private const int MaxFileBytes = 512 * 1024;
    private const int MaxTextLength = 2000;

    private readonly string _builtInDir;
    private readonly string _userDir;
    private readonly object _lock = new();

    public LanguageStore(string baseDir, string dataDir)
    {
        _builtInDir = Path.Combine(baseDir, "Ui", "lang");
        if (!Directory.Exists(_builtInDir))   // running from the build output of the repo
            _builtInDir = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "Ui", "lang"));
        _userDir = Path.Combine(dataDir, "lang");
        Directory.CreateDirectory(_userDir);
    }

    public string UserFolder => _userDir;

    [GeneratedRegex(@"^[a-z]{2,3}(-[A-Za-z0-9]{2,8})?$")]
    private static partial Regex CodePattern();

    public static bool IsValidCode(string? code) => code is not null && CodePattern().IsMatch(code);

    public sealed record Language(
        string Code, string Name, string Author, OrderedDictionary<string, string> Strings,
        bool BuiltIn, bool Custom);

    private string BuiltInPath(string code) => Path.Combine(_builtInDir, code + ".json");
    private string UserPath(string code) => Path.Combine(_userDir, code + ".json");

    private static Language? Read(string path, string code, bool builtIn, bool custom)
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > MaxFileBytes) return null;
            var root = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8))?.AsObject();
            if (root is null) return null;
            var meta = root["_meta"]?.AsObject();
            var strings = new OrderedDictionary<string, string>();
            if (root["strings"] is JsonObject obj)
                foreach (var (k, v) in obj)
                    if (v is JsonValue value && value.TryGetValue<string>(out var text)) strings[k] = text;
            return new Language(code, meta?["name"]?.GetValue<string>() ?? code,
                meta?["author"]?.GetValue<string>() ?? "", strings, builtIn, custom);
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException)
        {
            Console.WriteLine($"[lang] {Path.GetFileName(path)} ignored: {ex.Message}");
            return null;
        }
    }

    /// <summary>The user's file wins over the built-in one with the same code.</summary>
    public Language? Get(string code)
    {
        if (!IsValidCode(code)) return null;
        lock (_lock)
        {
            var builtIn = Read(BuiltInPath(code), code, true, false);
            var user = Read(UserPath(code), code, builtIn is not null, true);
            return user ?? builtIn;
        }
    }

    public IReadOnlyList<string> Codes()
    {
        var codes = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var dir in new[] { _builtInDir, _userDir })
            if (Directory.Exists(dir))
                foreach (var file in Directory.GetFiles(dir, "*.json"))
                {
                    var code = Path.GetFileNameWithoutExtension(file);
                    if (IsValidCode(code)) codes.Add(code);
                }
        return codes.ToList();
    }

    /// <summary>
    /// English as shipped: it alone decides which keys exist and in which order, so a user
    /// who edits (and empties) English texts can never make other languages lose keys.
    /// </summary>
    public Language? English()
    {
        lock (_lock) return Read(BuiltInPath(Master), Master, true, false) ?? Read(UserPath(Master), Master, false, true);
    }

    /// <summary>Own texts of a language over English (the user's English edits included): nothing is missing for the UI.</summary>
    public Dictionary<string, string>? Merged(string code)
    {
        var english = English();
        var lang = Get(code);
        if (english is null || lang is null) return null;
        var merged = new Dictionary<string, string>(english.Strings);
        void Overlay(Language? layer)
        {
            if (layer is null) return;
            foreach (var (k, v) in layer.Strings)
                if (merged.ContainsKey(k) && !string.IsNullOrWhiteSpace(v)) merged[k] = v;
        }
        lock (_lock) Overlay(Read(UserPath(Master), Master, true, true));
        Overlay(lang);
        return merged;
    }

    /// <summary>The deck can only draw plain ASCII with its current fonts.</summary>
    public static string DeckUnsupported(string text) =>
        new(text.Where(c => c is not '\n' && (c < ' ' || c > '~')).Distinct().ToArray());

    public Dictionary<string, string> DeckIssues(Language lang) =>
        lang.Strings.Where(kv => kv.Key.StartsWith("deck.", StringComparison.Ordinal))
            .Select(kv => (kv.Key, Bad: DeckUnsupported(kv.Value)))
            .Where(x => x.Bad.Length > 0).ToDictionary(x => x.Key, x => x.Bad);

    public object Describe(string code)
    {
        var english = English()!;
        var lang = Get(code)!;
        var translated = english.Strings.Keys.Count(k => lang.Strings.TryGetValue(k, out var v) && !string.IsNullOrWhiteSpace(v));
        return new
        {
            code,
            name = lang.Name,
            author = lang.Author,
            builtIn = lang.BuiltIn,
            custom = lang.Custom,
            modified = lang.BuiltIn && lang.Custom,
            total = english.Strings.Count,
            translated,
            missing = english.Strings.Count - translated,
            deckIssues = DeckIssues(lang).Count
        };
    }

    /// <summary>Validates and stores a translation in the user's folder. Returns an error text or null.</summary>
    public string? Save(string code, string? name, string? author, IDictionary<string, string>? strings)
    {
        if (!IsValidCode(code)) return "invalid code";
        if (string.IsNullOrWhiteSpace(name) || name.Length > 60) return "invalid name";
        var english = English();
        if (english is null || strings is null) return "no master language";
        var ordered = new OrderedDictionary<string, string>();
        foreach (var key in english.Strings.Keys)        // English decides which keys exist and their order
        {
            if (!strings.TryGetValue(key, out var text) || string.IsNullOrWhiteSpace(text)) continue;
            if (text.Length > MaxTextLength || text.Any(c => char.IsControl(c) && c != '\n')) return $"invalid text for {key}";
            ordered[key] = text.Trim();
        }
        var node = new JsonObject
        {
            ["_meta"] = new JsonObject { ["code"] = code, ["name"] = name.Trim(), ["author"] = (author ?? "").Trim() },
            ["strings"] = new JsonObject(ordered.Select(kv => KeyValuePair.Create<string, JsonNode?>(kv.Key, kv.Value)))
        };
        var json = node.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        if (json.Length > MaxFileBytes) return "file too large";
        lock (_lock)
        {
            var temp = UserPath(code) + ".tmp";
            File.WriteAllText(temp, json, new UTF8Encoding(false));
            File.Move(temp, UserPath(code), overwrite: true);
        }
        return null;
    }

    /// <summary>Removes the user's file: a built-in language goes back to the original.</summary>
    public bool Delete(string code)
    {
        if (!IsValidCode(code)) return false;
        lock (_lock)
        {
            var path = UserPath(code);
            if (!File.Exists(path)) return false;
            File.Delete(path);
            return true;
        }
    }
}
