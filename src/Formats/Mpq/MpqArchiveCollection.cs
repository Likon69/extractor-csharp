using System.IO;
using Microsoft.Extensions.Logging;
using MaNGOS.Extractor.Core.Interfaces;

namespace MaNGOS.Extractor.Formats.Mpq;

/// <summary>
/// Manages a collection of MPQ archives with lookup priority.
/// Archives are searched in order until a file is found (first-match wins).
/// </summary>
public sealed class MpqArchiveCollection : IArchiveReader
{
    private readonly List<MpqArchive> _archives;
    private readonly ILogger _logger;
    private readonly string _wowDirectory;

    /// <inheritdoc />
    public string ArchiveName => "ArchiveCollection";

    /// <summary>
    /// Creates a collection by discovering MPQ files in a WoW directory.
    /// </summary>
    public static MpqArchiveCollection FromWoWDirectory(string wowDir, string locale, ILoggerFactory loggerFactory)
    {
        var logger = loggerFactory.CreateLogger<MpqArchiveCollection>();
        var collection = new MpqArchiveCollection(wowDir, logger);
        collection.DiscoverAndOpenArchives(locale, loggerFactory);
        return collection;
    }

    private MpqArchiveCollection(string wowDir, ILogger logger)
    {
        _wowDirectory = wowDir;
        _archives = new List<MpqArchive>();
        _logger = logger;
    }

    private void DiscoverAndOpenArchives(string locale, ILoggerFactory loggerFactory)
    {
        var dataDir   = Path.Combine(_wowDirectory, "Data");
        var localeDir = Path.Combine(dataDir, locale); // e.g. Data/enUS

        // SkyFire 5.4.8 mounts model/misc/expansion archives and every
        // wow-update archive as StormLib patches on world.MPQ. MoP patches
        // can contain delta files, so independent first-match lookups are not
        // equivalent and must not be used for this client layout.
        if (TryOpenMopPatchChain(dataDir, localeDir, locale, loggerFactory))
            return;

        var paths = new List<string>();

        // MoP 5.4.8 uses incremental wow-update archives. They must be opened
        // before every base archive because archive lookup is first-match wins.
        AddUpdateArchives(paths, localeDir, $"wow-update-{locale}-*.MPQ");
        AddUpdateArchives(paths, dataDir, "wow-update-base-*.MPQ");

        // WotLK 3.3.5a layout: patches first (highest priority), then base, then locale
        // Locale patches
        AddIfExists(paths, localeDir, $"patch-{locale}-3.MPQ");
        AddIfExists(paths, localeDir, $"patch-{locale}-2.MPQ");
        AddIfExists(paths, localeDir, $"patch-{locale}.MPQ");

        // Root patches
        AddIfExists(paths, dataDir, "patch-3.MPQ");
        AddIfExists(paths, dataDir, "patch-2.MPQ");
        AddIfExists(paths, dataDir, "patch.MPQ");

        // Expansion and base archives
        AddIfExists(paths, dataDir, "lichking.MPQ");
        AddIfExists(paths, dataDir, "expansion.MPQ");
        AddIfExists(paths, dataDir, "common-2.MPQ");
        AddIfExists(paths, dataDir, "common.MPQ");

        // Locale files
        AddIfExists(paths, localeDir, $"base-{locale}.MPQ");
        AddIfExists(paths, localeDir, $"backup-{locale}.MPQ");
        AddIfExists(paths, localeDir, $"lichking-locale-{locale}.MPQ");
        AddIfExists(paths, localeDir, $"expansion-locale-{locale}.MPQ");
        AddIfExists(paths, localeDir, $"locale-{locale}.MPQ");

        // Safety net for clients with additional locale/root MPQs not listed above.
        // These are appended at lower priority to preserve patch-first resolution.
        AddAllMpqs(paths, localeDir);
        AddAllMpqs(paths, dataDir);

        if (paths.Count == 0)
            throw new MpqException($"No MPQ archives found. Checked: {dataDir} and {localeDir}. " +
                $"Verify WoW client path and locale ({locale}).");

        var logger = loggerFactory.CreateLogger<MpqArchive>();
        int failedCount = 0;

        foreach (var path in paths)
        {
            try
            {
                var archive = new MpqArchive(path, logger);
                _archives.Add(archive);
            }
            catch (Exception ex) when (ex is MpqException or DllNotFoundException or System.DllNotFoundException)
            {
                failedCount++;
                _logger.LogWarning(ex, "Failed to open archive: {Path}", path);
            }
        }

        _logger.LogInformation("Loaded {Count} MPQ archives ({Failed} failed)", _archives.Count, failedCount);

        if (_archives.Count == 0)
            throw new MpqException($"{paths.Count} MPQ files found but 0 could be opened. " +
                $"Check StormLib.dll is in the executable directory.");
    }

    private bool TryOpenMopPatchChain(string dataDir, string localeDir, string locale, ILoggerFactory loggerFactory)
    {
        string worldPath = Path.Combine(dataDir, "world.MPQ");
        string localePath = Path.Combine(localeDir, $"locale-{locale}.MPQ");
        if (!File.Exists(worldPath) || !File.Exists(localePath)
            || !Directory.EnumerateFiles(dataDir, "wow-update-base-*.MPQ").Any())
            return false;

        var archiveLogger = loggerFactory.CreateLogger<MpqArchive>();
        try
        {
            var world = new MpqArchive(worldPath, archiveLogger);
            foreach (string name in new[] { "model.MPQ", "misc.MPQ", "expansion1.MPQ", "expansion2.MPQ", "expansion3.MPQ", "expansion4.MPQ" })
                AttachIfPresent(world, Path.Combine(dataDir, name));
            foreach (string patch in GetUpdateArchives(dataDir, "wow-update-base-*.MPQ"))
                AttachIfPresent(world, patch);
            _archives.Add(world);

            var localeArchive = new MpqArchive(localePath, archiveLogger);
            foreach (string patch in GetUpdateArchives(localeDir, $"wow-update-{locale}-*.MPQ"))
                AttachIfPresent(localeArchive, patch);
            _archives.Insert(0, localeArchive);

            _logger.LogInformation("Mounted MoP patch chains: {World} + {Locale}", world.ArchiveName, localeArchive.ArchiveName);
            return true;
        }
        catch
        {
            foreach (var archive in _archives) archive.Dispose();
            _archives.Clear();
            throw;
        }
    }

    private void AttachIfPresent(MpqArchive archive, string patchPath)
    {
        if (!File.Exists(patchPath)) return;
        if (!archive.TryAttachPatch(patchPath))
            _logger.LogWarning("Could not attach MPQ patch {Patch} (Win32={Error})", patchPath, StormLib.GetLastErrorCode());
    }

    private static IEnumerable<string> GetUpdateArchives(string baseDir, string pattern)
        => Directory.EnumerateFiles(baseDir, pattern, SearchOption.TopDirectoryOnly)
            .OrderBy(GetUpdateBuild)
            .ThenBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase);

    private static void AddIfExists(List<string> list, string baseDir, string relative)
    {
        string fullPath = Path.Combine(baseDir, relative);
        if (File.Exists(fullPath) && !list.Contains(fullPath))
            list.Add(fullPath);
    }

    private static void AddAllMpqs(List<string> list, string baseDir)
    {
        if (!Directory.Exists(baseDir))
            return;

        foreach (var fullPath in Directory.EnumerateFiles(baseDir, "*.mpq", SearchOption.TopDirectoryOnly)
            .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
        {
            if (!list.Contains(fullPath, StringComparer.OrdinalIgnoreCase))
                list.Add(fullPath);
        }
    }

    private static void AddUpdateArchives(List<string> list, string baseDir, string pattern)
    {
        if (!Directory.Exists(baseDir))
            return;

        foreach (var fullPath in Directory.EnumerateFiles(baseDir, pattern, SearchOption.TopDirectoryOnly)
            .OrderByDescending(GetUpdateBuild)
            .ThenByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
        {
            if (!list.Contains(fullPath, StringComparer.OrdinalIgnoreCase))
                list.Add(fullPath);
        }
    }

    private static int GetUpdateBuild(string path)
    {
        string name = Path.GetFileNameWithoutExtension(path);
        int separator = name.LastIndexOf('-');
        return separator >= 0 && int.TryParse(name.AsSpan(separator + 1), out int build)
            ? build
            : -1;
    }

    /// <inheritdoc />
    public bool FileExists(string path)
    {
        foreach (var candidate in GetPathCandidates(path))
        {
            foreach (var archive in _archives)
            {
                if (archive.FileExists(candidate))
                    return true;
            }
        }
        return false;
    }

    /// <inheritdoc />
    public bool TryReadFile(string path, out ReadOnlyMemory<byte> data)
    {
        foreach (var candidate in GetPathCandidates(path))
        {
            foreach (var archive in _archives)
            {
                if (archive.TryReadFile(candidate, out data))
                    return true;
            }
        }

        data = default;
        return false;
    }

    /// <inheritdoc />
    public IEnumerable<string> ListFiles(string pattern)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var archive in _archives)
        {
            foreach (var file in archive.ListFiles(pattern))
            {
                if (seen.Add(file))
                    yield return file;
            }
        }
    }

    /// <summary>
    /// Iterate files matching <paramref name="pattern"/> in REVERSE archive
    /// priority order (lowest priority first, highest priority last) — so
    /// the caller can overwrite lower-priority files with higher-priority
    /// ones. Mirrors the C++ MaNGOS vmapexport.cpp loop:
    ///   for (ArchiveSet::reverse_iterator ar = gOpenArchives.rbegin(); ...)
    /// The callback is invoked immediately for each file (no pre-collection),
    /// which avoids keeping 50k+ SFileFind handles alive in memory.
    /// </summary>
    public void ForEachFileReversePriority(string pattern, Action<string> onFile)
    {
        for (int i = _archives.Count - 1; i >= 0; i--)
        {
            var archive = _archives[i];
            // Force the enumerator: ListFiles uses SFileFindFirstFile which
            // returns a handle that must be drained immediately.
            foreach (var file in archive.ListFiles(pattern))
            {
                onFile(file);
            }
        }
    }

    /// <inheritdoc />
    public Stream? OpenFileStream(string path)
    {
        foreach (var candidate in GetPathCandidates(path))
        {
            foreach (var archive in _archives)
            {
                var stream = archive.OpenFileStream(candidate);
                if (stream != null)
                    return stream;
            }
        }
        return null;
    }

    private static IEnumerable<string> GetPathCandidates(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            yield break;

        var candidates = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string value)
        {
            if (!string.IsNullOrWhiteSpace(value) && seen.Add(value))
                candidates.Add(value);
        }

        Add(path.Trim());

        var normalized = path.Trim().Replace('/', '\\');
        while (normalized.Contains("\\\\", StringComparison.Ordinal))
            normalized = normalized.Replace("\\\\", "\\", StringComparison.Ordinal);

        Add(normalized);
        Add(normalized.TrimStart('\\'));
        Add(normalized.Replace('\\', '/'));
        Add(normalized.TrimStart('\\').Replace('\\', '/'));

        foreach (var c in candidates)
            yield return c;
    }

    /// <inheritdoc />
    public int ArchiveCount => _archives.Count;

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (var archive in _archives)
            archive.Dispose();
        _archives.Clear();
    }
}
