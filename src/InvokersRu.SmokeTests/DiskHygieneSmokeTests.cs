using InvokersRu.Core.Patching;
using InvokersRu.Gui;
using System;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace InvokersRu.SmokeTests
{
    internal static class DiskHygieneSmokeTests
    {
        private const string Current = "runtime-cache-compatible-AAAA-111111111111";
        private const string Previous = "runtime-cache-compatible-BBBB-222222222222";
        private const string Older = "runtime-cache-compatible-CCCC-333333333333";
        private const string Oldest = "runtime-cache-win64-0.60.1239-444444444444";

        internal static void Run(Action<string> passed)
        {
            BackupRetentionSelectionCheck();
            passed("backup retention keeps the state's restore backup plus one previous and never prunes without a known current backup");
            BackupRetentionPruneCheck();
            passed("backup pruning after commit deletes only surplus backup folders and stops while any journal exists");
            DownloadSelectionCheck();
            passed("self-update cleanup selects only old GUID download folders and never the pending installer");
            DownloadDeletionCheck();
            passed("self-update cleanup deletes leftover installers and keeps locked, young, pending and foreign entries");
        }

        private static void BackupRetentionSelectionCheck()
        {
            DateTime now = new DateTime(2026, 11, 19, 12, 0, 0, DateTimeKind.Utc);
            var directories = new[]
            {
                (Current, now.AddDays(-30)), // The required backup is the oldest: age must not matter.
                (Previous, now.AddDays(-1)),
                (Older, now.AddDays(-2)),
                (Oldest, now.AddDays(-3)),
                ("not-a-backup", now.AddDays(-90)),
                ("manual copy", now.AddDays(-90))
            };

            var prunable = RuntimeCacheBackupRetention.SelectPrunable(directories, new[] { Current });
            Require(prunable.SequenceEqual(new[] { Older, Oldest }),
                "Retention must keep the required backup and the newest previous one, and delete only older backup folders.");

            Require(RuntimeCacheBackupRetention.SelectPrunable(directories, Array.Empty<string>()).Count == 0,
                "Without a known current backup nothing may be pruned.");
            Require(RuntimeCacheBackupRetention.SelectPrunable(directories, new[] { Current.ToLowerInvariant() })
                    .All(name => !string.Equals(name, Current, StringComparison.OrdinalIgnoreCase)),
                "The required backup was selected through a case difference.");
            Require(RuntimeCacheBackupRetention.SelectPrunable(directories, new[] { Current }, previousToKeep: 0)
                    .SequenceEqual(new[] { Previous, Older, Oldest }),
                "previousToKeep=0 must still keep the required backup.");
            Require(RuntimeCacheBackupRetention.SelectPrunable(
                    new[] { (Current, now), (Previous, now.AddDays(-1)) }, new[] { Current }).Count == 0,
                "Current plus one previous must be kept as is.");
            Require(!RuntimeCacheBackupRetention.SelectPrunable(directories, new[] { Current })
                    .Any(name => name is "not-a-backup" or "manual copy"),
                "Folders not created by the patcher must never be selected.");
        }

        private static void BackupRetentionPruneCheck()
        {
            string root = Path.Combine(Path.GetTempPath(), "InvokersRu-backup-retention-test-" + Guid.NewGuid().ToString("N"));
            try
            {
                string backups = Path.Combine(root, "backups");
                string statePath = Path.Combine(root, "state.v1.json");
                DateTime now = DateTime.UtcNow;
                string currentBackup = CreateBackup(backups, Current, now.AddDays(-30));
                CreateBackup(backups, Previous, now.AddDays(-1));
                CreateBackup(backups, Older, now.AddDays(-2));
                CreateBackup(backups, Oldest, now.AddDays(-3));
                string foreign = Directory.CreateDirectory(Path.Combine(backups, "keep-me")).FullName;
                File.WriteAllText(Path.Combine(foreign, "note.txt"), "user file");

                // No state: nothing is known to be required, so nothing is deleted.
                Require(RuntimeCacheBackupRetention.PruneAfterCommit(statePath) == 0
                    && Directory.GetDirectories(backups).Length == 5, "Backups were pruned without a committed state.");

                File.WriteAllText(statePath, JsonSerializer.Serialize(new PatchState
                {
                    BuildId = "runtime-cache-compatible-AAAA",
                    GameRoot = Path.Combine(root, "i18n"),
                    TargetPath = Path.Combine(root, "i18n", "dl_uk_UA.bin"),
                    BackupPath = currentBackup,
                    OriginalSha256 = new string('A', 64),
                    PatchedSha256 = new string('B', 64),
                    TranslationsSha256 = new string('C', 64),
                    AppliedAt = DateTimeOffset.UtcNow,
                    AppliedTranslations = 1
                }));

                // Any journal (even terminal) blocks pruning.
                string journals = Directory.CreateDirectory(Path.Combine(root, "journals")).FullName;
                string journal = Path.Combine(journals, Guid.NewGuid().ToString("N") + ".json");
                File.WriteAllText(journal, "{}");
                Require(RuntimeCacheBackupRetention.PruneAfterCommit(statePath) == 0
                    && Directory.GetDirectories(backups).Length == 5, "Backups were pruned while a journal existed.");
                File.Delete(journal);

                Require(RuntimeCacheBackupRetention.PruneAfterCommit(statePath) == 2, "Surplus backups were not pruned.");
                string[] left = Directory.GetDirectories(backups).Select(Path.GetFileName).OrderBy(name => name, StringComparer.Ordinal).ToArray()!;
                Require(left.SequenceEqual(new[] { "keep-me", Current, Previous }.OrderBy(name => name, StringComparer.Ordinal)),
                    "Pruning removed the restore backup, the previous backup or a foreign folder.");
                Require(File.Exists(currentBackup) && File.Exists(Path.Combine(foreign, "note.txt")),
                    "The restore backup or a foreign file was deleted.");

                // Idempotent.
                Require(RuntimeCacheBackupRetention.PruneAfterCommit(statePath) == 0, "A second prune deleted more backups.");
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
        }

        private static string CreateBackup(string backups, string name, DateTime lastWriteUtc)
        {
            string directory = Directory.CreateDirectory(Path.Combine(backups, name)).FullName;
            string backup = Path.Combine(directory, new string('A', 64) + ".dl_uk_UA.bin");
            File.WriteAllBytes(backup, new byte[] { 1, 2, 3 });
            File.WriteAllBytes(Path.Combine(directory, "source.dl_en_US.bin"), new byte[] { 4 });
            File.WriteAllBytes(Path.Combine(directory, "source.dl_uk_UA.bin.ver"), new byte[] { 5 });
            Directory.SetLastWriteTimeUtc(directory, lastWriteUtc);
            return backup;
        }

        private static void DownloadSelectionCheck()
        {
            DateTime now = new DateTime(2026, 11, 19, 12, 0, 0, DateTimeKind.Utc);
            string old = Guid.NewGuid().ToString("N");
            string pending = Guid.NewGuid().ToString("N");
            string young = Guid.NewGuid().ToString("N");
            string future = Guid.NewGuid().ToString("N");
            var entries = new[]
            {
                (old, now.AddDays(-10)),
                (pending, now.AddDays(-10)),
                (young, now - PatcherUpdateClient.StaleDownloadMinimumAge + TimeSpan.FromSeconds(1)),
                (future, now.AddHours(1)),
                ("manual", now.AddDays(-10)),
                (old.ToUpperInvariant(), now.AddDays(-10)), // Not produced by Guid "N" formatting.
                (old + "0", now.AddDays(-10))
            };

            var stale = PatcherUpdateClient.SelectStaleDownloads(entries, now, keepName: pending);
            Require(stale.SequenceEqual(new[] { old }),
                "Download cleanup must select only old GUID folders and never the pending, young, future or foreign ones.");
            Require(PatcherUpdateClient.SelectStaleDownloads(entries, now).Contains(pending),
                "An old folder without a pending installer must be selectable.");
            Require(PatcherUpdateClient.SelectStaleDownloads(
                    new[] { (old, now - PatcherUpdateClient.StaleDownloadMinimumAge) }, now).Count == 1,
                "A folder exactly at the minimum age must be selectable.");
        }

        private static void DownloadDeletionCheck()
        {
            string root = Path.Combine(Path.GetTempPath(), "InvokersRu-download-cleanup-test-" + Guid.NewGuid().ToString("N"));
            try
            {
                string downloads = Path.Combine(root, "downloads");
                DateTime old = DateTime.UtcNow.AddDays(-3);
                string stale = CreateDownload(downloads, old);
                string pending = CreateDownload(downloads, old);
                string locked = CreateDownload(downloads, old);
                string young = CreateDownload(downloads, DateTime.UtcNow);
                string foreign = Directory.CreateDirectory(Path.Combine(downloads, "manual")).FullName;
                File.WriteAllBytes(Path.Combine(foreign, "keep.exe"), new byte[] { 1 });
                Directory.SetLastWriteTimeUtc(foreign, old);
                File.WriteAllBytes(Path.Combine(root, "accepted-envelope.v1.json"), new byte[] { 1 });

                string lockedInstaller = Directory.GetFiles(locked).Single();
                (int Deleted, int Remaining) result;
                // Same sharing as a running Setup image / the pending guard: no delete sharing.
                using (new FileStream(lockedInstaller, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    result = PatcherUpdateClient.DeleteStaleDownloads(root, Directory.GetFiles(pending).Single());
                }

                Require(result.Deleted == 1 && result.Remaining == 3, $"Unexpected cleanup result {result}.");
                Require(!Directory.Exists(stale), "A leftover installer folder was not deleted.");
                Require(Directory.GetFiles(pending).Length == 1, "The pending installer was deleted.");
                Require(Directory.GetFiles(young).Length == 1, "A just-downloaded installer was deleted.");
                Require(File.Exists(lockedInstaller), "A locked (running) installer was deleted.");
                Require(File.Exists(Path.Combine(foreign, "keep.exe")), "A foreign folder was touched.");
                Require(File.Exists(Path.Combine(root, "accepted-envelope.v1.json")), "Accepted self-update history was touched.");

                // Once released and without a pending installer, the old folders go; the young one stays.
                Directory.SetLastWriteTimeUtc(locked, old);
                File.SetLastWriteTimeUtc(lockedInstaller, old);
                result = PatcherUpdateClient.DeleteStaleDownloads(root);
                Require(result.Deleted == 2 && result.Remaining == 1 && Directory.Exists(young)
                    && !Directory.Exists(locked) && !Directory.Exists(pending), $"Retry cleanup result {result} is wrong.");

                Require(PatcherUpdateClient.DeleteStaleDownloads(Path.Combine(root, "missing")) == (0, 0),
                    "A missing download root must be a no-op.");
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
        }

        private static string CreateDownload(string downloads, DateTime lastWriteUtc)
        {
            string directory = Directory.CreateDirectory(Path.Combine(downloads, Guid.NewGuid().ToString("N"))).FullName;
            string installer = Path.Combine(directory, "InvokersRu-3.1.15-Setup.exe");
            File.WriteAllBytes(installer, new byte[] { 0x4D, 0x5A });
            File.SetLastWriteTimeUtc(installer, lastWriteUtc);
            Directory.SetLastWriteTimeUtc(directory, lastWriteUtc);
            return directory;
        }

        private static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }
    }
}
