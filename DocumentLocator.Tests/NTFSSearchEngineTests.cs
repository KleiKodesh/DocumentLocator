using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using DocumentLocator;

namespace DocumentLocator.Tests
{
    /// <summary>
    /// Benchmarks and correctness checks for the MFT crawl + Lucene index pipeline.
    /// Tests must run as Administrator (raw volume access requires elevation).
    ///
    /// Test 1: Verify the index actually loaded (document count sanity check).
    /// Test 2: Verify a known file can be found.
    /// Test 3: Benchmark a broad search — should return instantly.
    /// </summary>
    [TestClass]
    public class IndexTests
    {
        private static readonly string IndexPath =
            Path.Combine(Path.GetTempPath(),
                "FSSearchTest_Index_" + Guid.NewGuid().ToString("N").Substring(0, 8));

        private static PathIndex _index;

        [ClassInitialize]
        public static void Build(TestContext _)
        {
            var drives = MftCrawler.GetNtfsDrives();
            Assert.IsTrue(drives.Count > 0, "No NTFS drives found.");

            _index = new PathIndex(IndexPath);

            // Crawl the first NTFS drive and benchmark each phase separately
            var sw = Stopwatch.StartNew();

            var paths = MftCrawler.EnumeratePaths(drives[0].Name[0]).ToList();
            sw.Stop();
            Console.WriteLine(
                $"[BENCHMARK] MFT crawl   : {sw.Elapsed.TotalSeconds:F2}s  ({paths.Count:N0} paths)");

            sw.Restart();
            _index.RebuildFrom(paths);
            sw.Stop();
            Console.WriteLine(
                $"[BENCHMARK] Lucene write: {sw.Elapsed.TotalSeconds:F2}s");

            // Re-open to measure cold-load time (simulates the UI opening an existing index)
            _index.Dispose();
            sw.Restart();
            _index = new PathIndex(IndexPath);
            int loaded = _index.Count();
            sw.Stop();
            Console.WriteLine(
                $"[BENCHMARK] Index load  : {sw.Elapsed.TotalMilliseconds:F1}ms  ({loaded:N0} docs)");
        }

        [ClassCleanup]
        public static void Cleanup()
        {
            _index?.Dispose();
            if (Directory.Exists(IndexPath))
                Directory.Delete(IndexPath, recursive: true);
        }

        // ── Test 1: index actually loaded ─────────────────────────────────────────

        [TestMethod]
        public void IndexIsLoaded()
        {
            int count = _index.Count();
            Console.WriteLine($"[VERIFY] Index document count: {count:N0}");
            Assert.IsTrue(count > 1_000,
                $"Expected >1,000 indexed paths on a real Windows drive, got {count:N0}.");
        }

        // ── Test 2: can actually find files ───────────────────────────────────────

        [TestMethod]
        public void SearchFindsKnownFile()
        {
            // Look for any .pdf or .docx in the Windows folder — proves the full
            // volume was indexed (not just the root directory).
            // Search is word-based: "windows" and "pdf" both must appear in the path.
            //
            // .exe files are intentionally NOT indexed (not in AllowedExtensions),
            // so we search for a document format we know exists.
            var results = _index.Search("windows pdf");
            Console.WriteLine($"[VERIFY] 'windows pdf' hits: {results.Count}");
            foreach (var r in results.Take(5)) Console.WriteLine($"  {r}");

            // Fallback: just look for any .docx anywhere on the drive
            if (results.Count == 0)
            {
                results = _index.Search("docx");
                Console.WriteLine($"[VERIFY] 'docx' hits: {results.Count}");
                foreach (var r in results.Take(5)) Console.WriteLine($"  {r}");
            }

            Assert.IsTrue(results.Count > 0,
                "No matching files found. The MFT crawl likely did not cover the full volume, " +
                "or there are no indexed document files on this drive.");
        }

        // ── Test 3: broad search is fast ──────────────────────────────────────────

        [TestMethod]
        public void BroadSearchIsFast()
        {
            // Search for a common word that should match many paths
            var sw      = Stopwatch.StartNew();
            var results = _index.Search("windows");
            sw.Stop();

            Console.WriteLine($"[BENCHMARK] 'windows' search : {sw.Elapsed.TotalMilliseconds:F1}ms");
            Console.WriteLine($"[BENCHMARK] 'windows' results: {results.Count:N0}");

            Assert.IsTrue(results.Count > 0,
                "Expected to find paths containing 'windows'.");

            // A Lucene WildcardQuery scan should complete well under 3 seconds even
            // on a large index. The first run may be slower due to OS file-cache cold start.
            Assert.IsTrue(sw.Elapsed.TotalMilliseconds < 3_000,
                $"Search took {sw.Elapsed.TotalMilliseconds:F0}ms — expected under 3s.");
        }
    }
}
