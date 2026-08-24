using System.Collections.Generic;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using DocumentLocator;

namespace DocumentLocator.Tests
{
    /// <summary>
    /// Tests ExcludedFoldersPersistence — the single owner of the excluded-folders
    /// feature (JSON storage + search-time filtering) shared by the net48 pipe service,
    /// KitveiHakodeshService, and both settings dialogs.
    /// Self-contained — no running service, no Lucene index needed.
    /// </summary>
    [TestClass]
    public class ExcludedFoldersTests
    {
        // ── IsExcluded: the separator boundary ───────────────────────────────────

        [TestMethod]
        public void IsExcluded_ChildOfExcludedFolder_IsExcluded()
        {
            var excluded = new List<string> { @"C:\Foo" };
            Assert.IsTrue(ExcludedFoldersPersistence.IsExcluded(@"C:\Foo\a.pdf", excluded));
            Assert.IsTrue(ExcludedFoldersPersistence.IsExcluded(@"C:\Foo\deep\nested\b.docx", excluded));
        }

        [TestMethod]
        public void IsExcluded_TheFolderItself_IsExcluded()
        {
            var excluded = new List<string> { @"C:\Foo" };
            Assert.IsTrue(ExcludedFoldersPersistence.IsExcluded(@"C:\Foo", excluded));
        }

        /// <summary>
        /// The regression this class exists for: a naive StartsWith also swallows a sibling
        /// whose name merely begins with the excluded folder's name.
        /// </summary>
        [TestMethod]
        public void IsExcluded_SiblingWithSharedPrefix_IsNotExcluded()
        {
            var excluded = new List<string> { @"C:\Foo" };
            Assert.IsFalse(ExcludedFoldersPersistence.IsExcluded(@"C:\FooBar\a.pdf", excluded));
            Assert.IsFalse(ExcludedFoldersPersistence.IsExcluded(@"C:\Foothill\b.pdf", excluded));
        }

        [TestMethod]
        public void IsExcluded_IsCaseInsensitive()
        {
            var excluded = new List<string> { @"C:\Users\Alice\Downloads" };
            Assert.IsTrue(ExcludedFoldersPersistence.IsExcluded(@"c:\users\alice\downloads\x.pdf", excluded));
        }

        [TestMethod]
        public void IsExcluded_TrailingSeparatorOnConfiguredFolder_IsIgnored()
        {
            Assert.IsTrue(ExcludedFoldersPersistence.IsExcluded(
                @"D:\Temp\x.pdf", new List<string> { @"D:\Temp\" }));
            Assert.IsFalse(ExcludedFoldersPersistence.IsExcluded(
                @"D:\Temporary\x.pdf", new List<string> { @"D:\Temp\" }));
        }

        [TestMethod]
        public void IsExcluded_ForwardSlashBoundary_IsExcluded()
        {
            Assert.IsTrue(ExcludedFoldersPersistence.IsExcluded(
                "C:/Foo/a.pdf", new List<string> { "C:/Foo" }));
        }

        [TestMethod]
        public void IsExcluded_EmptyOrNullInputs_AreSafe()
        {
            Assert.IsFalse(ExcludedFoldersPersistence.IsExcluded(@"C:\Foo\a.pdf", null));
            Assert.IsFalse(ExcludedFoldersPersistence.IsExcluded(@"C:\Foo\a.pdf", new List<string>()));
            Assert.IsFalse(ExcludedFoldersPersistence.IsExcluded(null, new List<string> { @"C:\Foo" }));
            // A blank entry must never exclude everything. "\\" and "/" trim to an EMPTY
            // prefix, which is the case the length guard exists for — a bare "   " does not
            // reach it, so test the separators themselves.
            Assert.IsFalse(ExcludedFoldersPersistence.IsExcluded(
                @"C:\Foo\a.pdf", new List<string> { "", "\\", "/", "   " }));
        }

        // ── Filter: result list + total bookkeeping ──────────────────────────────

        [TestMethod]
        public void Filter_DropsExcludedEntries_AndReducesTotal()
        {
            var entries = new List<PathEntry>
            {
                new PathEntry(@"C:\Keep\a.pdf", "0"),
                new PathEntry(@"C:\Foo\b.pdf", "0"),
                new PathEntry(@"C:\FooBar\c.pdf", "0"),
            };
            int total = 3;

            var kept = ExcludedFoldersPersistence.Filter(
                entries, new List<string> { @"C:\Foo" }, ref total);

            Assert.AreEqual(2, kept.Count);
            Assert.AreEqual(2, total);
            Assert.AreEqual(@"C:\Keep\a.pdf", kept[0].Path);
            Assert.AreEqual(@"C:\FooBar\c.pdf", kept[1].Path); // shared prefix survives
        }

        /// <summary>
        /// With a search limit active, `total` is the full match count and can exceed the
        /// page size. Dropping n entries from the page reduces the total by n — but the
        /// total must never fall below the number actually returned.
        /// </summary>
        [TestMethod]
        public void Filter_TotalNeverFallsBelowKeptCount()
        {
            var entries = new List<PathEntry>
            {
                new PathEntry(@"C:\Foo\a.pdf", "0"),
                new PathEntry(@"C:\Keep\b.pdf", "0"),
            };
            int total = 1; // deliberately inconsistent/low

            var kept = ExcludedFoldersPersistence.Filter(
                entries, new List<string> { @"C:\Foo" }, ref total);

            Assert.AreEqual(1, kept.Count);
            Assert.AreEqual(1, total);
            Assert.IsTrue(total >= kept.Count);
        }

        [TestMethod]
        public void Filter_NothingExcluded_ReturnsInputUnchanged()
        {
            var entries = new List<PathEntry> { new PathEntry(@"C:\Keep\a.pdf", "0") };
            int total = 1;

            var kept = ExcludedFoldersPersistence.Filter(
                entries, new List<string> { @"C:\Other" }, ref total);

            Assert.AreSame(entries, kept); // no needless allocation
            Assert.AreEqual(1, total);
        }

        [TestMethod]
        public void Filter_EmptyExclusionList_ReturnsInputUnchanged()
        {
            var entries = new List<PathEntry> { new PathEntry(@"C:\Keep\a.pdf", "0") };
            int total = 1;

            Assert.AreSame(entries, ExcludedFoldersPersistence.Filter(
                entries, new List<string>(), ref total));
            Assert.AreSame(entries, ExcludedFoldersPersistence.Filter(
                entries, null, ref total));
        }

        // ── JSON round-trip ──────────────────────────────────────────────────────

        /// <summary>
        /// A scratch root standing in for the install folder, with the index directory
        /// inside it. The list is written NEXT TO that index directory, so the whole
        /// root — not just the index — is what a test has to clean up.
        /// </summary>
        private static string NewScratchRoot()
            => Path.Combine(Path.GetTempPath(), "doclocator-excl-" + Path.GetRandomFileName());

        [TestMethod]
        public void SaveThenLoad_RoundTripsWindowsPaths()
        {
            string root      = NewScratchRoot();
            string indexPath = Path.Combine(root, "filesystemindex");
            try
            {
                var original = new List<string>
                {
                    @"C:\Users\Alice\Downloads",
                    @"D:\Temp",
                    @"C:\תיקייה עברית\מסמכים", // non-ASCII must survive the UTF-8 write
                };

                ExcludedFoldersPersistence.Save(indexPath, original);
                var loaded = ExcludedFoldersPersistence.Load(indexPath);

                CollectionAssert.AreEqual(original, loaded);
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        }

        [TestMethod]
        public void Save_OverwritesAnExistingList()
        {
            string root      = NewScratchRoot();
            string indexPath = Path.Combine(root, "filesystemindex");
            try
            {
                // The second Save takes the File.Replace branch rather than File.Move.
                ExcludedFoldersPersistence.Save(indexPath, new List<string> { @"C:\First" });
                ExcludedFoldersPersistence.Save(indexPath, new List<string> { @"D:\Second" });

                CollectionAssert.AreEqual(
                    new List<string> { @"D:\Second" },
                    ExcludedFoldersPersistence.Load(indexPath));

                // No staging or backup files may be left behind. Temp names are unique per
                // save, so match on the extension rather than one exact name.
                string dir = Path.GetDirectoryName(ExcludedFoldersPersistence.FilePath(indexPath));
                Assert.AreEqual(0, Directory.GetFiles(dir, "*.tmp").Length,
                    "the staging file should have been moved into place, not left on disk");
                Assert.AreEqual(0, Directory.GetFiles(dir, "*.bak").Length,
                    "no backup should survive a successful save");
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        }

        [TestMethod]
        public void Save_LeavesTheExistingListIntact_WhenTheSwapCannotComplete()
        {
            // The whole point of the relocation is that the user's list is never destroyed.
            // Hold the target open so the swap cannot complete, and assert that what is on
            // disk afterwards is still a READABLE list — never nothing.
            string root      = NewScratchRoot();
            string indexPath = Path.Combine(root, "filesystemindex");
            try
            {
                var original = new List<string> { @"D:\PrivateFolder" };
                ExcludedFoldersPersistence.Save(indexPath, original);
                string file = ExcludedFoldersPersistence.FilePath(indexPath);

                // An exclusive handle makes File.Replace (and the fallback's move) fail.
                using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    try { ExcludedFoldersPersistence.Save(indexPath, new List<string> { @"C:\New" }); }
                    catch { /* failing is fine; losing the list is not */ }
                }

                Assert.IsTrue(File.Exists(file), "the original list must still be on disk");
                var after = ExcludedFoldersPersistence.Load(indexPath);
                Assert.AreEqual(1, after.Count, "the list must not have been emptied");
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        }

        [TestMethod]
        public void Load_MissingFile_ReturnsEmptyList()
        {
            string indexPath = Path.Combine(
                Path.GetTempPath(),
                "doclocator-excl-missing-" + Path.GetRandomFileName(),
                "filesystemindex");
            var loaded = ExcludedFoldersPersistence.Load(indexPath);
            Assert.IsNotNull(loaded);
            Assert.AreEqual(0, loaded.Count);
        }

        // ── Location: the whole point of the fix ─────────────────────────────────

        [TestMethod]
        public void FilePath_SitsBesideTheIndexDirectory_NotInsideIt()
        {
            // Inside the index directory it would be destroyed by the recursive delete
            // a reindex performs — which is exactly how upgrades used to wipe the list.
            Assert.AreEqual(
                Path.Combine(@"C:\KleiKodesh", "excluded_folders.json"),
                ExcludedFoldersPersistence.FilePath(@"C:\KleiKodesh\filesystemindex"));
        }

        [TestMethod]
        public void FilePath_IgnoresATrailingSeparator()
        {
            Assert.AreEqual(
                ExcludedFoldersPersistence.FilePath(@"C:\KleiKodesh\filesystemindex"),
                ExcludedFoldersPersistence.FilePath(@"C:\KleiKodesh\filesystemindex\"));
        }

        [TestMethod]
        public void SavedList_SurvivesDeletingTheIndexDirectory()
        {
            string root      = NewScratchRoot();
            string indexPath = Path.Combine(root, "filesystemindex");
            try
            {
                Directory.CreateDirectory(indexPath);
                File.WriteAllText(Path.Combine(indexPath, "segments.gen"), "index data");

                var original = new List<string> { @"C:\Users\Alice\Downloads" };
                ExcludedFoldersPersistence.Save(indexPath, original);

                // Exactly what TriggerReindex does on every install.
                Directory.Delete(indexPath, recursive: true);

                CollectionAssert.AreEqual(original, ExcludedFoldersPersistence.Load(indexPath));
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        }

        // ── Migration from the pre-9.0.5 location ────────────────────────────────

        [TestMethod]
        public void Load_MigratesAListLeftInsideTheIndexDirectory()
        {
            string root      = NewScratchRoot();
            string indexPath = Path.Combine(root, "filesystemindex");
            try
            {
                // Simulate an upgraded machine: the only copy is the old in-index one.
                Directory.CreateDirectory(indexPath);
                File.WriteAllText(
                    Path.Combine(indexPath, "excluded_folders.json"),
                    @"[""C:\\Users\\Alice\\Downloads"",""D:\\Temp""]",
                    System.Text.Encoding.UTF8);

                var loaded = ExcludedFoldersPersistence.Load(indexPath);

                CollectionAssert.AreEqual(
                    new List<string> { @"C:\Users\Alice\Downloads", @"D:\Temp" }, loaded);

                // and it has been rewritten where a reindex cannot reach it
                Assert.IsTrue(File.Exists(ExcludedFoldersPersistence.FilePath(indexPath)));
                Directory.Delete(indexPath, recursive: true);
                CollectionAssert.AreEqual(loaded, ExcludedFoldersPersistence.Load(indexPath));
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        }

        [TestMethod]
        public void Load_PrefersTheCurrentLocationOverTheLegacyOne()
        {
            string root      = NewScratchRoot();
            string indexPath = Path.Combine(root, "filesystemindex");
            try
            {
                Directory.CreateDirectory(indexPath);
                File.WriteAllText(
                    Path.Combine(indexPath, "excluded_folders.json"),
                    @"[""C:\\Stale""]", System.Text.Encoding.UTF8);

                ExcludedFoldersPersistence.Save(indexPath, new List<string> { @"C:\Current" });

                CollectionAssert.AreEqual(
                    new List<string> { @"C:\Current" },
                    ExcludedFoldersPersistence.Load(indexPath));
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        }
    }
}
