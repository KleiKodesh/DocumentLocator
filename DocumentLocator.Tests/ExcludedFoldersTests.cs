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
            // A blank entry must never exclude everything.
            Assert.IsFalse(ExcludedFoldersPersistence.IsExcluded(
                @"C:\Foo\a.pdf", new List<string> { "", "   \\" }));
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

        [TestMethod]
        public void SaveThenLoad_RoundTripsWindowsPaths()
        {
            string directory = Path.Combine(
                Path.GetTempPath(), "doclocator-excl-" + Path.GetRandomFileName());
            try
            {
                var original = new List<string>
                {
                    @"C:\Users\Alice\Downloads",
                    @"D:\Temp",
                    @"C:\תיקייה עברית\מסמכים", // non-ASCII must survive the UTF-8 write
                };

                ExcludedFoldersPersistence.Save(directory, original);
                var loaded = ExcludedFoldersPersistence.Load(directory);

                CollectionAssert.AreEqual(original, loaded);
            }
            finally
            {
                if (Directory.Exists(directory)) Directory.Delete(directory, true);
            }
        }

        [TestMethod]
        public void Load_MissingFile_ReturnsEmptyList()
        {
            string directory = Path.Combine(
                Path.GetTempPath(), "doclocator-excl-missing-" + Path.GetRandomFileName());
            var loaded = ExcludedFoldersPersistence.Load(directory);
            Assert.IsNotNull(loaded);
            Assert.AreEqual(0, loaded.Count);
        }

        [TestMethod]
        public void FilePath_IsExcludedFoldersJsonInsideIndexDirectory()
        {
            Assert.AreEqual(
                Path.Combine(@"C:\index", "excluded_folders.json"),
                ExcludedFoldersPersistence.FilePath(@"C:\index"));
        }
    }
}
