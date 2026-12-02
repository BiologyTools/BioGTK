#nullable enable

namespace BioGTK
{
    /// <summary>Finds reusable automation recordings by their filename without the JSON extension.</summary>
    public sealed class RecordingLibrary
    {
        public string DirectoryPath { get; }

        internal RecordingLibrary(string directoryPath)
        {
            DirectoryPath = Path.GetFullPath(directoryPath);
        }

        public IReadOnlyList<string> GetNames() => GetNames(DirectoryPath);

        internal static IReadOnlyList<string> GetNames(string directoryPath) => GetFiles(directoryPath)
            .Select(path => Path.GetFileNameWithoutExtension(path))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(name => name, StringComparer.Ordinal)
            .ToArray();

        public Automation.Recording Load(string name) => Automation.Recording.Load(FindFile(DirectoryPath, name));

        internal static string FindFile(string directoryPath, string name)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            // Match a file in the library so a supplied name cannot resolve outside it.
            var file = GetFiles(directoryPath)
                .Where(path => string.Equals(Path.GetFileNameWithoutExtension(path), name, StringComparison.Ordinal))
                .OrderByDescending(path => Path.GetExtension(path) == ".json")
                .ThenBy(path => path, StringComparer.Ordinal)
                .FirstOrDefault();
            if (file == null)
                throw new FileNotFoundException($"Saved recording '{name}' was not found.");

            return file;
        }

        internal static bool HasJsonExtension(string path) =>
            string.Equals(Path.GetExtension(path), ".json", StringComparison.OrdinalIgnoreCase);

        private static IEnumerable<string> GetFiles(string directoryPath)
        {
            try
            {
                return Directory.GetFiles(directoryPath)
                    .Where(path => HasJsonExtension(path) && !string.IsNullOrWhiteSpace(Path.GetFileNameWithoutExtension(path)));
            }
            catch (DirectoryNotFoundException)
            {
                return Array.Empty<string>();
            }
        }
    }
}
