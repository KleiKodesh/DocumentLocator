using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using DocumentLocator;

namespace DocumentLocator.Tests
{
    /// <summary>
    /// Unit tests for MftCrawler.ResolvePath — no Admin / raw volume access required.
    ///
    /// Regression for the bug where the top-most directory was dropped from the path.
    /// e.g.  C:\Users\Admin\file.docx  was resolved as  C:\Admin\file.docx
    /// because parts[0] (after reverse) was overwritten with the drive root instead
    /// of being prepended.
    /// </summary>
    [TestClass]
    public class PathResolutionTests
    {
        // FRN constants — arbitrary non-zero values
        private const ulong FRN_ROOT  = 5;   // NTFS volume root (self-referential)
        private const ulong FRN_USERS = 10;
        private const ulong FRN_ADMIN = 20;
        private const ulong FRN_DOCS  = 30;
        private const ulong FRN_FILE  = 40;

        /// <summary>
        /// Builds a snapshot that represents:
        ///   C:\Users\Admin\Documents\file.docx
        /// Volume root is the self-referential entry (ParentFrn == Frn, name ".").
        /// </summary>
        private static Dictionary<ulong, MftCrawler.MftSnapshotEntry> BuildSnapshot()
        {
            return new Dictionary<ulong, MftCrawler.MftSnapshotEntry>
            {
                [FRN_ROOT]  = new MftCrawler.MftSnapshotEntry { Frn = FRN_ROOT,  ParentFrn = FRN_ROOT,  Name = ".",         IsDirectory = true  },
                [FRN_USERS] = new MftCrawler.MftSnapshotEntry { Frn = FRN_USERS, ParentFrn = FRN_ROOT,  Name = "Users",     IsDirectory = true  },
                [FRN_ADMIN] = new MftCrawler.MftSnapshotEntry { Frn = FRN_ADMIN, ParentFrn = FRN_USERS, Name = "Admin",     IsDirectory = true  },
                [FRN_DOCS]  = new MftCrawler.MftSnapshotEntry { Frn = FRN_DOCS,  ParentFrn = FRN_ADMIN, Name = "Documents", IsDirectory = true  },
                [FRN_FILE]  = new MftCrawler.MftSnapshotEntry { Frn = FRN_FILE,  ParentFrn = FRN_DOCS,  Name = "file.docx", IsDirectory = false },
            };
        }

        [TestMethod]
        public void ResolvePath_DeepPath_AllSegmentsPresent()
        {
            var snapshot = BuildSnapshot();
            string result = MftCrawler.ResolvePath(FRN_FILE, "file.docx", FRN_DOCS, snapshot, "C:");

            Assert.AreEqual(@"C:\Users\Admin\Documents\file.docx", result,
                "All path segments must be present — no folder should be dropped.");
        }

        [TestMethod]
        public void ResolvePath_FileInRoot_NoDuplicateDriveLetter()
        {
            // File sits directly on the drive root: C:\file.docx
            var snapshot = new Dictionary<ulong, MftCrawler.MftSnapshotEntry>
            {
                [FRN_ROOT] = new MftCrawler.MftSnapshotEntry { Frn = FRN_ROOT, ParentFrn = FRN_ROOT, Name = ".", IsDirectory = true },
                [FRN_FILE] = new MftCrawler.MftSnapshotEntry { Frn = FRN_FILE, ParentFrn = FRN_ROOT, Name = "file.docx", IsDirectory = false },
            };

            string result = MftCrawler.ResolvePath(FRN_FILE, "file.docx", FRN_ROOT, snapshot, "C:");

            Assert.AreEqual(@"C:\file.docx", result,
                "File at drive root should produce C:\\file.docx, not C:\\C:\\file.docx.");
        }

        [TestMethod]
        public void ResolvePath_UsersNotSkipped_Regression()
        {
            // Explicit regression: C:\Users\Admin\foo.docx must NOT collapse to C:\Admin\foo.docx
            var snapshot = new Dictionary<ulong, MftCrawler.MftSnapshotEntry>
            {
                [FRN_ROOT]  = new MftCrawler.MftSnapshotEntry { Frn = FRN_ROOT,  ParentFrn = FRN_ROOT,  Name = ".",       IsDirectory = true  },
                [FRN_USERS] = new MftCrawler.MftSnapshotEntry { Frn = FRN_USERS, ParentFrn = FRN_ROOT,  Name = "Users",   IsDirectory = true  },
                [FRN_ADMIN] = new MftCrawler.MftSnapshotEntry { Frn = FRN_ADMIN, ParentFrn = FRN_USERS, Name = "Admin",   IsDirectory = true  },
                [FRN_FILE]  = new MftCrawler.MftSnapshotEntry { Frn = FRN_FILE,  ParentFrn = FRN_ADMIN, Name = "foo.docx",IsDirectory = false },
            };

            string result = MftCrawler.ResolvePath(FRN_FILE, "foo.docx", FRN_ADMIN, snapshot, "C:");

            StringAssert.Contains(result, "Users",
                "The 'Users' folder must appear in the resolved path.");
            Assert.AreEqual(@"C:\Users\Admin\foo.docx", result);
        }

        [TestMethod]
        public void ResolvePath_MissingAncestor_ReturnsNull()
        {
            // If the ancestor chain is broken (e.g. deleted entry), ResolvePath returns null
            var snapshot = new Dictionary<ulong, MftCrawler.MftSnapshotEntry>
            {
                // FRN_ADMIN is missing — chain cannot be resolved
                [FRN_FILE] = new MftCrawler.MftSnapshotEntry { Frn = FRN_FILE, ParentFrn = FRN_ADMIN, Name = "foo.docx", IsDirectory = false },
            };

            string result = MftCrawler.ResolvePath(FRN_FILE, "foo.docx", FRN_ADMIN, snapshot, "C:");

            Assert.IsNull(result, "Missing ancestor should return null, not a partial path.");
        }
    }
}
