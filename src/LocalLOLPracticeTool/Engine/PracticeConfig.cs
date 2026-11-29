using System;
using System.IO;
using System.Text.Json;

namespace LocalLOLPracticeTool.Engine;

/// <summary>
/// The program's settings file, <c>practice.json</c>. Everything that differs between one machine or one
/// champion and the next lives here; nothing about it is compiled in.
///
/// <para>Paths are resolved relative to the file itself, so the shipped folder can be moved to any drive. The
/// file is looked for beside the executable first and then up to eight folders above it, which is what lets a
/// debug build six levels down still find the one at the project root.</para>
/// </summary>
internal sealed class PracticeConfig
{
    public const string FileName = "practice.json";

    /// <summary>Where the file was read from, or would have been read from when it is missing.</summary>
    public required string ConfigPath { get; init; }

    /// <summary>The League <c>Game</c> folder to read assets from: the bundled <c>content</c> folder by default,
    /// or an installed client. Null when neither exists.</summary>
    public string? GameDirectory { get; init; }

    /// <summary>A skin override project (a folder holding one sub-folder per champion). Optional: the bundled
    /// content already carries the replacement model.</summary>
    public string? ProjectRoot { get; init; }

    /// <summary>The installed client used as the <em>source</em> for <c>--pack</c>. Only read by the packer.</summary>
    public string? SourceGameDirectory { get; init; }

    /// <summary>Champion folder name inside the game's WADs, e.g. <c>Fiora</c>.</summary>
    public string Champion { get; init; } = "Fiora";

    /// <summary>Skin number, 0 being the classic skin.</summary>
    public int Skin { get; init; }

    public static PracticeConfig Load()
    {
        string path = FindPath();
        if (!File.Exists(path)) return new PracticeConfig { ConfigPath = path };

        string baseDirectory = Path.GetDirectoryName(path)!;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            return new PracticeConfig
            {
                ConfigPath = path,
                GameDirectory = ResolveFolder(root, baseDirectory, "game"),
                ProjectRoot = ResolveFolder(root, baseDirectory, "project"),
                SourceGameDirectory = ResolveFolder(root, baseDirectory, "source"),
                Champion = ReadString(root, "champion") ?? "Fiora",
                Skin = ReadInt(root, "skin") ?? 0,
            };
        }
        catch
        {
            return new PracticeConfig { ConfigPath = path };
        }
    }

    private static string FindPath()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        for (int depth = 0; depth < 8 && directory is not null; depth++, directory = directory.Parent)
        {
            string candidate = Path.Combine(directory.FullName, FileName);
            if (File.Exists(candidate)) return candidate;
        }
        return Path.Combine(AppContext.BaseDirectory, FileName);
    }

    /// <summary>The <c>game</c> folder to read from: the configured one, else the bundled <c>content</c> folder
    /// when the file says nothing. Returns null only when neither is usable.</summary>
    public static string? ResolveGameDirectory(PracticeConfig config)
        => config.GameDirectory ?? FindSiblingContent(config.ConfigPath);

    private static string? FindSiblingContent(string configPath)
    {
        var directory = new DirectoryInfo(Path.GetDirectoryName(configPath)!);
        for (int depth = 0; depth < 8 && directory is not null; depth++, directory = directory.Parent)
        {
            string candidate = Path.Combine(directory.FullName, "content");
            if (Directory.Exists(Path.Combine(candidate, "DATA", "FINAL"))) return candidate;
        }
        return null;
    }

    private static string? ReadString(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static int? ReadInt(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number)
            ? number : null;

    /// <summary>A path-valued field, made absolute against the config file and required to exist.</summary>
    private static string? ResolveFolder(JsonElement root, string baseDirectory, string name)
    {
        string? text = ReadString(root, name);
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            string full = Path.IsPathRooted(text) ? text : Path.GetFullPath(Path.Combine(baseDirectory, text));
            return Directory.Exists(full) ? full : null;
        }
        catch { return null; }
    }
}
