using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace InvokersRu.Core.Patching
{
    /// <summary>
    /// Bounds the number of immutable runtime-cache backups kept under <c>runtime-cache\backups</c>.
    /// The backup referenced by the committed state (the only one a restore can use) and any backup named
    /// by a transaction journal are never selected. Of the remaining backup directories only the newest
    /// <see cref="PreviousBackupsToKeep"/> survive. Archived history records are opaque metadata and are
    /// never used to restore, so they do not pin their old backups.
    /// </summary>
    internal static class RuntimeCacheBackupRetention
    {
        internal const int PreviousBackupsToKeep = 1;

        // SafeProfileId: "<profile id>-<first 12 hex of SHA-256(profile id)>". Anything else is not ours.
        private static readonly Regex BackupDirectoryName = new Regex(
            "^[A-Za-z0-9._-]{1,128}-[0-9A-Fa-f]{12}$", RegexOptions.CultureInvariant);

        internal static bool IsBackupDirectoryName(string name) => BackupDirectoryName.IsMatch(name);

        /// <summary>
        /// Pure selection: returns the names of backup directories that may be deleted. Returns nothing when
        /// no directory is known to be required, so a missing or unreadable state can never cause pruning.
        /// </summary>
        internal static IReadOnlyList<string> SelectPrunable(
            IEnumerable<(string Name, DateTime LastWriteUtc)> directories,
            IEnumerable<string> requiredNames,
            int previousToKeep = PreviousBackupsToKeep)
        {
            ArgumentNullException.ThrowIfNull(directories);
            ArgumentNullException.ThrowIfNull(requiredNames);
            if (previousToKeep < 0) throw new ArgumentOutOfRangeException(nameof(previousToKeep));
            var required = new HashSet<string>(requiredNames.Where(name => !string.IsNullOrEmpty(name)),
                StringComparer.OrdinalIgnoreCase);
            if (required.Count == 0) return Array.Empty<string>();

            return directories
                .Where(entry => IsBackupDirectoryName(entry.Name) && !required.Contains(entry.Name))
                .GroupBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.OrderByDescending(entry => entry.LastWriteUtc).First())
                .OrderByDescending(entry => entry.LastWriteUtc)
                .ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
                .Skip(previousToKeep)
                .Select(entry => entry.Name)
                .ToArray();
        }

        /// <summary>
        /// Deletes surplus backup directories after a committed apply. Must be called under the execution
        /// lock with no active journal. Never throws for ordinary file-system problems: a failed cleanup must
        /// not turn a completed, verified patch into an error. Returns the number of deleted directories.
        /// </summary>
        internal static int PruneAfterCommit(string statePath)
        {
            try
            {
                string stateRoot = Path.GetDirectoryName(Path.GetFullPath(statePath))
                    ?? throw new InvalidDataException("Runtime state has no parent directory.");
                string backupRoot = Path.Combine(stateRoot, "backups");
                if (!Directory.Exists(backupRoot)) return 0;
                PatchService.RejectExistingReparseComponents(backupRoot, "runtime-cache backup root");

                // Any journal file (even a terminal one) means a transaction may still need its backup.
                string journals = PatchJournalStore.JournalDirectory(statePath);
                if (Directory.Exists(journals) && Directory.EnumerateFiles(journals, "*.json").Any()) return 0;

                PatchState? state = PatchPlanner.TryLoadState(statePath);
                if (state == null || string.IsNullOrWhiteSpace(state.BackupPath)) return 0;
                string? required = RequiredDirectoryName(backupRoot, state.BackupPath);
                if (required == null || !File.Exists(state.BackupPath)) return 0;

                var candidates = new List<(string Name, DateTime LastWriteUtc)>();
                foreach (string directory in Directory.EnumerateDirectories(backupRoot))
                {
                    var info = new DirectoryInfo(directory);
                    if ((info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    candidates.Add((info.Name, info.LastWriteTimeUtc));
                }

                int deleted = 0;
                foreach (string name in SelectPrunable(candidates, new[] { required }))
                {
                    if (TryDeleteBackupDirectory(Path.Combine(backupRoot, name))) deleted++;
                }
                return deleted;
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException
                || exception is InvalidDataException || exception is ArgumentException || exception is NotSupportedException
                || exception is System.Security.SecurityException)
            {
                return 0;
            }
        }

        private static string? RequiredDirectoryName(string backupRoot, string backupPath)
        {
            string parent = Path.GetDirectoryName(Path.GetFullPath(backupPath)) ?? string.Empty;
            string parentOfParent = Path.GetDirectoryName(parent) ?? string.Empty;
            if (!string.Equals(
                    parentOfParent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    Path.GetFullPath(backupRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase))
                return null; // The state's backup lives elsewhere: we cannot prove what is safe, so prune nothing.
            return Path.GetFileName(parent);
        }

        private static bool TryDeleteBackupDirectory(string directory)
        {
            try
            {
                var info = new DirectoryInfo(directory);
                if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0) return false;
                // Backup directories are flat. A nested directory is unexpected content: leave it alone.
                if (info.EnumerateDirectories().Any()) return false;
                foreach (FileInfo file in info.EnumerateFiles())
                {
                    if ((file.Attributes & FileAttributes.ReparsePoint) != 0) return false;
                }
                foreach (FileInfo file in info.EnumerateFiles())
                {
                    if ((file.Attributes & FileAttributes.ReadOnly) != 0) file.Attributes &= ~FileAttributes.ReadOnly;
                    file.Delete();
                }
                info.Delete(recursive: false);
                return true;
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException
                || exception is System.Security.SecurityException)
            {
                return false;
            }
        }
    }
}
