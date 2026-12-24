using System.Text.Json;
using System.Text.Json.Serialization;
using Lumora.Launcher.Core.Settings;

namespace Lumora.Launcher.Core.Custom;

[JsonConverter(typeof(JsonStringEnumConverter<GameLoader>))]
public enum GameLoader
{
    Vanilla,
    NeoForge,
    Fabric,
}

[JsonConverter(typeof(JsonStringEnumConverter<ContentKind>))]
public enum ContentKind
{
    Mod,
    ResourcePack,
    Shader,
}

[JsonConverter(typeof(JsonStringEnumConverter<ContentSource>))]
public enum ContentSource
{
    Local,
    Modrinth,
    CurseForge,
}

/// <summary>A mod, resource pack or shader pack installed into a player's own build.</summary>
public sealed class ContentEntry
{
    public ContentKind Kind { get; set; }
    public ContentSource Source { get; set; }
    /// <summary>Project id in the catalog (Modrinth project id or CurseForge mod id).</summary>
    public string? ProjectId { get; set; }
    /// <summary>Version id (Modrinth) or file id (CurseForge).</summary>
    public string? VersionId { get; set; }
    public string? Title { get; set; }
    public string? VersionNumber { get; set; }
    public string? IconUrl { get; set; }
    /// <summary>File name inside the content folder (without ".disabled").</summary>
    public required string FileName { get; set; }
    public string? Sha1 { get; set; }
    public bool Enabled { get; set; } = true;
    /// <summary>Installed only because another entry requires it.</summary>
    public bool IsDependency { get; set; }

    public static string FolderOf(ContentKind kind) => kind switch
    {
        ContentKind.Mod => "mods",
        ContentKind.ResourcePack => "resourcepacks",
        ContentKind.Shader => "shaderpacks",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };
}

/// <summary>A build the player assembled: Minecraft version, loader, content and own game settings.</summary>
public sealed class CustomInstance
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string Name { get; set; }
    /// <summary>PNG file name inside the instance folder, or null for the default icon.</summary>
    public string? Icon { get; set; }
    public required string MinecraftVersion { get; set; }
    public GameLoader Loader { get; set; }
    public string? LoaderVersion { get; set; }
    /// <summary>CmlLib version name after installation (e.g. "fabric-loader-0.16.9-1.21.1").</summary>
    public string? InstalledVersionName { get; set; }
    /// <summary>Loader and Minecraft version that <see cref="InstalledVersionName"/> belongs to.</summary>
    public string? InstalledFor { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastPlayedAt { get; set; }
    /// <summary>Where it came from: "modrinth:&lt;version id&gt;", "curseforge:&lt;file id&gt;", "import" or null.</summary>
    public string? Origin { get; set; }
    public bool OverrideGlobal { get; set; }
    public GameSettings Game { get; set; } = new();
    public List<ContentEntry> Content { get; set; } = [];

    [JsonIgnore]
    public string LoaderText => Loader switch
    {
        GameLoader.Vanilla => "Vanilla",
        _ => $"{Loader} {LoaderVersion}",
    };

    /// <summary>Key of what must be installed; when it changes the version is installed again.</summary>
    [JsonIgnore]
    public string InstallKey => $"{MinecraftVersion}|{Loader}|{LoaderVersion}";

    [JsonIgnore]
    public bool NeedsInstall => InstalledVersionName is null || InstalledFor != InstallKey;
}

/// <summary>Player builds in &lt;data&gt;/custom/&lt;id&gt;: instance.json plus the game folder "minecraft".</summary>
public sealed class CustomInstanceStore(LauncherPaths paths, Func<LauncherSettings> settings)
{
    public const string FileName = "instance.json";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public string Root => Path.Combine(paths.DataDirectory(settings()), "custom");

    public string Folder(Guid id) => Path.Combine(Root, id.ToString("N"));

    /// <summary>The game directory (.minecraft equivalent) of a build.</summary>
    public string GameDir(Guid id) => Path.Combine(Folder(id), "minecraft");

    public IReadOnlyList<CustomInstance> List()
    {
        if (!Directory.Exists(Root))
            return [];
        EnsureNotReparsePoint(Root);
        var result = new List<CustomInstance>();
        foreach (var dir in Directory.EnumerateDirectories(Root))
        {
            if (IsReparsePoint(dir))
                continue;
            if (Load(Path.Combine(dir, FileName)) is { } instance)
                result.Add(instance);
        }
        return result.OrderByDescending(i => i.LastPlayedAt ?? i.CreatedAt).ToList();
    }

    public CustomInstance? Get(Guid id)
    {
        EnsureInstancePathSafe(id);
        return Load(Path.Combine(Folder(id), FileName));
    }

    public void Save(CustomInstance instance)
    {
        if (instance.Id == Guid.Empty)
            throw new ArgumentException("Сборка должна иметь ненулевой идентификатор.", nameof(instance));
        Directory.CreateDirectory(Root);
        EnsureNotReparsePoint(Root);
        EnsureInstancePathSafe(instance.Id);
        var folder = Folder(instance.Id);
        Directory.CreateDirectory(GameDir(instance.Id));
        var file = Path.Combine(folder, FileName);
        EnsureNotReparsePoint(file);
        var tmp = file + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream))
                writer.Write(JsonSerializer.Serialize(instance, Json));
            EnsureNotReparsePoint(file);
            File.Move(tmp, file, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp))
                File.Delete(tmp);
        }
    }

    public CustomInstance Create(string name, string minecraftVersion, GameLoader loader, string? loaderVersion)
    {
        var instance = new CustomInstance
        {
            Name = CleanName(name),
            MinecraftVersion = minecraftVersion,
            Loader = loader,
            LoaderVersion = loader == GameLoader.Vanilla ? null : loaderVersion,
        };
        Save(instance);
        return instance;
    }

    public void Delete(Guid id)
    {
        EnsureNotReparsePoint(Root);
        var folder = Folder(id);
        if (Directory.Exists(folder) || File.Exists(folder) || IsReparsePoint(folder))
            DeleteDirectoryTreeNoFollow(folder);
    }

    /// <summary>Copies a build with all its worlds and content under a new id.</summary>
    public CustomInstance Duplicate(Guid id)
    {
        var source = Get(id) ?? throw new InvalidOperationException("Сборка не найдена.");
        var copy = JsonSerializer.Deserialize<CustomInstance>(JsonSerializer.Serialize(source, Json), Json)!;
        copy.Id = Guid.NewGuid();
        copy.Name = CleanName(source.Name + " (копия)");
        copy.CreatedAt = DateTimeOffset.UtcNow;
        copy.LastPlayedAt = null;
        var destination = Folder(copy.Id);
        try
        {
            CopyDirectory(Folder(id), destination);
            Save(copy);
        }
        catch
        {
            if (Directory.Exists(destination))
                DeleteDirectoryTreeNoFollow(destination);
            throw;
        }
        return copy;
    }

    public static string CleanName(string name)
    {
        var clean = new string((name ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (clean.Length == 0)
            clean = "Моя сборка";
        return clean.Length > 64 ? clean[..64] : clean;
    }

    private static CustomInstance? Load(string file)
    {
        try
        {
            EnsureNotReparsePoint(file);
            return File.Exists(file) ? JsonSerializer.Deserialize<CustomInstance>(File.ReadAllText(file), Json) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void CopyDirectory(string from, string to)
    {
        EnsureNotReparsePoint(from);
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from))
        {
            EnsureNotReparsePoint(file);
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        }
        foreach (var dir in Directory.EnumerateDirectories(from))
        {
            EnsureNotReparsePoint(dir);
            CopyDirectory(dir, Path.Combine(to, Path.GetFileName(dir)));
        }
    }

    private void EnsureInstancePathSafe(Guid id)
    {
        var root = Path.GetFullPath(Root);
        var gameDirectory = Path.GetFullPath(GameDir(id));
        var relative = Path.GetRelativePath(root, gameDirectory);
        if (Path.IsPathRooted(relative) || relative == ".."
            || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidDataException("Путь сборки вышел за пределы каталога пользовательских сборок.");
        EnsureNoReparsePath(root, relative);
    }

    private static void EnsureNoReparsePath(string root, string relative)
    {
        EnsureNotReparsePoint(root);
        var current = root;
        foreach (var segment in relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            EnsureNotReparsePoint(current);
        }
    }

    private static void EnsureNotReparsePoint(string path)
    {
        if (IsReparsePoint(path))
            throw new InvalidDataException($"Путь пользовательской сборки проходит через ссылку или junction: {path}");
    }

    private static bool IsReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static void DeleteDirectoryTreeNoFollow(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            if ((attributes & FileAttributes.Directory) != 0)
                Directory.Delete(path, recursive: false);
            else
                File.Delete(path);
            return;
        }

        foreach (var file in Directory.EnumerateFiles(path))
            File.Delete(file);
        foreach (var directory in Directory.EnumerateDirectories(path))
            DeleteDirectoryTreeNoFollow(directory);
        Directory.Delete(path, recursive: false);
    }
}
