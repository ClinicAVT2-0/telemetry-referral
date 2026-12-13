using System.Text.Json;

namespace ClinicAVT.App.Core.Features.Referral.Pathways;

public sealed record PathwayLoadResult(
    string FileName,
    PathwayDefinition? Pathway,
    IReadOnlyList<string> Errors)
{
    public bool IsValid => Pathway is not null && Errors.Count == 0;
}

/// <summary>
/// Loads and validates pre-processed clinical pathway JSON graphs from disk.
/// </summary>
public static class PathwayStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = false,
        ReadCommentHandling = JsonCommentHandling.Disallow,
    };

    public static PathwayLoadResult LoadFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fileName = Path.GetFileName(path);

        PathwayDefinition? pathway;
        try
        {
            var json = File.ReadAllText(path);
            pathway = JsonSerializer.Deserialize<PathwayDefinition>(json, JsonOptions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new PathwayLoadResult(fileName, null, [$"failed to parse JSON: {ex.Message}"]);
        }

        if (pathway is null)
        {
            return new PathwayLoadResult(fileName, null, ["JSON deserialized to null"]);
        }

        var errors = PathwayValidator.Validate(pathway);
        return new PathwayLoadResult(fileName, pathway, errors);
    }

    public static IReadOnlyList<PathwayLoadResult> LoadDirectory(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (!Directory.Exists(directory))
        {
            return [];
        }

        var results = new List<PathwayLoadResult>();
        foreach (var file in Directory.EnumerateFiles(directory, "*.json").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            results.Add(LoadFile(file));
        }

        return results;
    }

    /// <summary>
    /// Walks upward from <paramref name="startDirectory"/> to locate a <c>pathways</c> directory.
    /// Works both from the staged app output folder (via junction) and from test output folders.
    /// </summary>
    public static string? FindPathwaysDirectory(string startDirectory)
    {
        var dir = startDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            var candidate = Path.Combine(dir, "pathways");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            dir = Path.GetDirectoryName(dir);
        }

        return null;
    }
}
