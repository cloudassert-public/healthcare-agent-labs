using System.Text.Json;

namespace Labs.Common;

/// <summary>Writes the audit record of a lab 04 run to <c>labs/runs/</c>. It never contains a key or the model endpoint address.</summary>
public static class AuditFile
{
    /// <summary>Saves <paramref name="record"/> as <c>runs/&lt;lab&gt;-&lt;scenario&gt;-&lt;yyyyMMdd-HHmmss&gt;.json</c> and returns its path.</summary>
    public static string Write(LabSettings settings, string lab, string scenario, object record)
    {
        var folder = Path.Combine(FindLabsFolder(), "runs");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, $"{lab}-{scenario}-{DateTime.Now:yyyyMMdd-HHmmss}.json");

        // Belt and braces: whatever went into the record, the saved text never carries the endpoint address or a key.
        File.WriteAllText(path, settings.Redact(JsonSerializer.Serialize(record, LabJson.Indented)));
        return path;
    }

    /// <summary>The <c>labs</c> folder: found by walking up from the working directory, then from the binary.</summary>
    private static string FindLabsFolder()
    {
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
            for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
            {
                if (dir.Name == "labs" && Directory.Exists(Path.Combine(dir.FullName, "fixtures"))) return dir.FullName;
                var nested = Path.Combine(dir.FullName, "labs");
                if (Directory.Exists(Path.Combine(nested, "fixtures"))) return nested;
            }
        return Directory.GetCurrentDirectory();
    }

    /// <summary>The path as shown on screen: relative to the repository when possible.</summary>
    public static string Display(string path)
    {
        var marker = $"{Path.DirectorySeparatorChar}labs{Path.DirectorySeparatorChar}";
        var i = path.LastIndexOf(marker, StringComparison.Ordinal);
        return i >= 0 ? path[(i + 1)..] : path;
    }
}
