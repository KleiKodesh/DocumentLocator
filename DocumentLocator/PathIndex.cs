using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Lucene.Net.Analysis;
using Lucene.Net.Analysis.TokenAttributes;
using Lucene.Net.Documents;
using Lucene.Net.Index;
using Lucene.Net.Search;
using Lucene.Net.Store;
using Lucene.Net.Util;

namespace DocumentLocator
{
    /// <summary>
    /// On-disk Lucene index over full file paths from the NTFS MFT.
    ///
    /// Each document stores a single field: the full path lowercased.
    ///
    /// Searching splits the query on whitespace and requires every word to appear
    /// somewhere in the path as a substring — equivalent to:
    ///   paths.Where(p => p.Contains(word1) && p.Contains(word2) && ...)
    /// Each word becomes a *word* WildcardQuery so mid-word matches are included.
    /// </summary>
    public sealed class PathIndex : IDisposable
    {
        private const LuceneVersion VERSION  = LuceneVersion.LUCENE_48;
        private const string        FLD_PATH = "path";
        private const string        FLD_DATE = "date";  // last-write time as Unix milliseconds (stored, not indexed)

        /// <summary>
        /// If the USN journal delta for a drive contains more than this fraction
        /// of the current indexed document count, skip incremental update and do
        /// a full MFT rebuild instead — it's cheaper at that point.
        /// 0.20 = 20% of indexed paths changed → full rebuild.
        /// </summary>
        private const double RebuildThresholdFraction = 0.20;

        /// <summary>
        /// Default index location: an "index" subfolder in the current AppDomain's base directory.
        ///
        /// This is typically the folder where the executing assembly (service exe or library caller)
        /// lives. When the service is deployed alongside the demo, both see the same path.
        /// </summary>
        public static readonly string DefaultIndexPath =
            System.IO.Path.Combine(
                AppDomain.CurrentDomain.BaseDirectory,
                "filesystemindex");

        private readonly string          _indexPath;
        private readonly FSDirectory     _directory;
        private readonly IndexWriter     _writer;
        private          SearcherManager _searcherManager;

        // ── Construction ──────────────────────────────────────────────────────────

        public PathIndex(string indexPath)
        {
            _indexPath = indexPath;
            System.IO.Directory.CreateDirectory(indexPath);
            _directory = FSDirectory.Open(new DirectoryInfo(indexPath));

            // PathAnalyzer — each path is one token, stored exactly as-is.
            // Searching uses WildcardQuery so no tokenization is needed at query time.
            var config = new IndexWriterConfig(VERSION, new PathAnalyzer())
            {
                OpenMode = OpenMode.CREATE_OR_APPEND
            };

            _writer          = new IndexWriter(_directory, config);
            _searcherManager = new SearcherManager(_writer, applyAllDeletes: true, searcherFactory: null);
        }

        // ── Build / Update ────────────────────────────────────────────────────────

        /// <summary>
        /// Smart startup: if a USN cursor exists for every drive, applies only the
        /// delta since the last run (fast — seconds). Falls back to a full MFT
        /// rebuild for any drive whose cursor is missing or stale.
        /// <paramref name="progress"/> receives a status string at each milestone.
        /// </summary>
        public void Build(Action<string> progress = null, CancellationToken ct = default)
        {
            var drives = MftCrawler.GetNtfsDrives();
            if (drives.Count == 0)
            {
                // No NTFS volume detected — index whatever fixed drives exist
                // through the recursive directory walk instead of giving up.
                drives = FallbackCrawler.GetFallbackDrives();
                if (drives.Count == 0)
                    throw new InvalidOperationException("No indexable drives found.");
            }

            foreach (var drive in drives)
            {
                ct.ThrowIfCancellationRequested();
                char letter = drive.Name[0];

                UsnJournal.Cursor cursor;
                bool hasCursor = UsnJournal.TryLoadCursor(_indexPath, letter, out cursor);

                if (hasCursor)
                {
                    progress?.Invoke($"Updating index for {letter}: via USN journal…");
                    UsnJournal.Cursor advancedCursor = default;
                    bool ok;
                    try
                    {
                        ok = UpdateFromJournal(letter, cursor, out advancedCursor, progress, ct);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        // Journal read blocked (e.g. cursor saved by an elevated run,
                        // now running without admin) — fall through to a full rebuild.
                        ok = false;
                        progress?.Invoke($"{letter}: journal read failed ({ex.Message}), rebuilding…");
                    }

                    if (ok)
                    {
                        UsnJournal.SaveCursor(_indexPath, letter, advancedCursor);
                        progress?.Invoke($"✓ {letter}: updated incrementally");
                        continue;
                    }

                    progress?.Invoke($"{letter}: journal cursor stale, rebuilding…");
                }
                // Full rebuild for this drive: MFT crawl with automatic fallback to
                // a recursive directory walk when the MFT is blocked or yields nothing.
                var paths = FallbackCrawler.EnumeratePathsWithFallback(
                    letter,
                    msg => progress?.Invoke(msg),
                    count => progress?.Invoke($"Crawling {letter}:… {count:N0} entries"),
                    ct);

                ct.ThrowIfCancellationRequested();
                progress?.Invoke($"Writing {paths.Count:N0} paths for {letter}:…");
                RebuildDrive(letter, paths);

                try
                {
                    var newCursor = UsnJournal.GetCurrentCursor(letter);
                    UsnJournal.SaveCursor(_indexPath, letter, newCursor);
                }
                catch
                {
                    // No USN access (non-admin / non-NTFS) — without a cursor the next
                    // startup simply does another full build via the fallback path.
                }
                progress?.Invoke($"✓ {letter}: full rebuild done ({paths.Count:N0} paths)");
            }

            _writer.Commit();
            _searcherManager.MaybeRefreshBlocking();
            progress?.Invoke($"Index ready — {Count():N0} total paths");
        }

        private bool UpdateFromJournal(
            char driveLetter, UsnJournal.Cursor cursor,
            out UsnJournal.Cursor advancedCursor,
            Action<string> progress, CancellationToken ct)
        {
            var deleted  = new List<UsnJournal.ChangeRecord>();
            var upserted = new List<UsnJournal.ChangeRecord>();

            UsnJournal.ReadChangesResult readResult;
            foreach (var rec in UsnJournal.ReadChanges(driveLetter, cursor, out readResult))
            {
                ct.ThrowIfCancellationRequested();
                switch (rec.Reason)
                {
                    case UsnJournal.ChangeReason.Deleted:
                    case UsnJournal.ChangeReason.RenamedOldName:
                        deleted.Add(rec);  break;
                    case UsnJournal.ChangeReason.Created:
                    case UsnJournal.ChangeReason.RenamedNewName:
                        upserted.Add(rec); break;
                }
            }

            advancedCursor = readResult.AdvancedCursor;

            if (!readResult.Ok)
                return false;

            if (deleted.Count == 0 && upserted.Count == 0)
                return true;

            // ── Rebuild threshold ─────────────────────────────────────────────────
            // If the delta is large relative to the index size, a full MFT rebuild
            // is cheaper than resolving and applying thousands of individual changes.
            int totalDelta   = deleted.Count + upserted.Count;
            int currentCount = Count();
            if (currentCount > 0 &&
                totalDelta > currentCount * RebuildThresholdFraction)
            {
                progress?.Invoke(
                    $"{driveLetter}: {totalDelta:N0} changes ({totalDelta * 100 / currentCount}% of index) " +
                    $"— full rebuild is cheaper than incremental update");
                return false;   // signal caller to do a full rebuild
            }

            progress?.Invoke(
                $"Applying {upserted.Count} addition(s) and {deleted.Count} deletion(s) for {driveLetter}:…");

            foreach (var rec in deleted)
            {
                if (rec.IsDirectory)
                    RemoveByPathPrefix(char.ToLower(driveLetter) + ":", rec.Name);
                else
                    RemoveByName(char.ToLower(driveLetter) + ":", rec.Name);
            }

            if (upserted.Count > 0)
            {
                var frnSet = new HashSet<ulong>();
                foreach (var rec in upserted) { frnSet.Add(rec.Frn); frnSet.Add(rec.ParentFrn); }

                var snapshot = MftCrawler.SnapshotEntries(driveLetter, frnSet, ct);
                string root  = char.ToUpper(driveLetter) + ":";

                foreach (var rec in upserted)
                {
                    if (rec.IsDirectory) continue;
                    string fullPath = MftCrawler.ResolvePath(
                        rec.Frn, rec.Name, rec.ParentFrn, snapshot, root);
                    if (fullPath != null)
                        _writer.UpdateDocument(
                            new Term(FLD_PATH, fullPath.ToLowerInvariant()),
                            MakeDocument(fullPath));
                }
            }

            return true;
        }

        // ── Write ─────────────────────────────────────────────────────────────────

        /// <summary>
        /// Replaces the entire index with a fresh set of paths.
        /// Used for first-time builds or forced full rebuilds.
        /// </summary>
        public void RebuildFrom(IEnumerable<string> paths)
        {
            _writer.DeleteAll();
            foreach (var path in paths)
                _writer.AddDocument(MakeDocument(path));
            _writer.Commit();
            _searcherManager.MaybeRefreshBlocking();
        }

        /// <summary>
        /// Replaces all documents for a single drive letter with a fresh set of paths.
        /// Used when one drive needs a full rebuild while others are updated incrementally.
        /// </summary>
        private void RebuildDrive(char driveLetter, IEnumerable<string> paths)
        {
            // Delete everything on this drive: paths start with "c:\" etc.
            string prefix = char.ToLower(driveLetter) + ":";
            _writer.DeleteDocuments(new WildcardQuery(new Term(FLD_PATH, prefix + "*")));
            foreach (var path in paths)
                _writer.AddDocument(MakeDocument(path));
            // Caller commits after all drives are processed
        }

        /// <summary>Adds or updates a single path (used by USN journal upsert).</summary>
        public void AddOrUpdate(string fullPath)
        {
            _writer.UpdateDocument(new Term(FLD_PATH, fullPath.ToLowerInvariant()), MakeDocument(fullPath));
            _writer.Commit();
            _searcherManager.MaybeRefreshBlocking();
        }

        /// <summary>Removes a path (used by USN journal delete).</summary>
        public void Remove(string fullPath)
        {
            _writer.DeleteDocuments(new Term(FLD_PATH, fullPath.ToLowerInvariant()));
            _writer.Commit();
            _searcherManager.MaybeRefreshBlocking();
        }

        /// <summary>
        /// Removes all indexed paths on <paramref name="drive"/> whose filename
        /// matches <paramref name="name"/> (case-insensitive).
        /// Used when a file is deleted and we only know its name, not its full path.
        /// </summary>
        private void RemoveByName(string drive, string name)
        {
            // Search for *\name on this drive and delete matching docs
            string pattern = drive.ToLowerInvariant() + "*\\" + name.ToLowerInvariant();
            _writer.DeleteDocuments(new WildcardQuery(new Term(FLD_PATH, pattern)));
        }

        /// <summary>
        /// Removes all indexed paths on <paramref name="drive"/> under a directory
        /// called <paramref name="dirName"/>. Used when a directory is deleted.
        /// </summary>
        private void RemoveByPathPrefix(string drive, string dirName)
        {
            // Match anything containing \dirName\ on this drive
            string pattern = drive.ToLowerInvariant() + "*\\" + dirName.ToLowerInvariant() + "\\*";
            _writer.DeleteDocuments(new WildcardQuery(new Term(FLD_PATH, pattern)));
        }

        // Pre-built field types:
        //   PathFieldType — indexed (DOCS_ONLY) + stored, no norms, no frequencies, no positions.
        //   DateFieldType — stored only (not indexed); holds the last-write Unix ms as a string.
        private static readonly FieldType PathFieldType = BuildPathFieldType();
        private static readonly FieldType DateFieldType = BuildDateFieldType();

        private static FieldType BuildPathFieldType()
        {
            var ft = new FieldType();
            ft.IsIndexed        = true;
            ft.IsStored         = true;
            ft.IsTokenized      = false;
            ft.IndexOptions     = IndexOptions.DOCS_ONLY;  // no TF, no positions
            ft.OmitNorms        = true;
            ft.StoreTermVectors = false;
            ft.Freeze();
            return ft;
        }

        private static FieldType BuildDateFieldType()
        {
            var ft = new FieldType();
            ft.IsIndexed        = false;
            ft.IsStored         = true;
            ft.IsTokenized      = false;
            ft.OmitNorms        = true;
            ft.StoreTermVectors = false;
            ft.Freeze();
            return ft;
        }

        private static readonly DateTime UnixEpoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        private static string GetLastWriteUnixMs(string fullPath)
        {
            try
            {
                var info = new FileInfo(fullPath);
                if (info.Exists)
                {
                    long ms = (long)(info.LastWriteTimeUtc - UnixEpoch).TotalMilliseconds;
                    return ms.ToString();
                }
            }
            catch { }
            return "0";
        }

        private static Document MakeDocument(string fullPath)
        {
            var doc = new Document();
            doc.Add(new Field(FLD_PATH, fullPath.ToLowerInvariant(), PathFieldType));
            doc.Add(new Field(FLD_DATE, GetLastWriteUnixMs(fullPath), DateFieldType));
            return doc;
        }

        // ── Search ────────────────────────────────────────────────────────────────

        /// <summary>
        /// Returns path+date pairs where ALL words in <paramref name="input"/> appear as
        /// substrings — equivalent to:
        ///   paths.Where(p => p.Contains(word1) && p.Contains(word2) && ...)
        ///
        /// Each word is wrapped as *word* so mid-word matches are included.
        /// Optionally scope to a single drive letter (e.g. 'C').
        ///
        /// <paramref name="limit"/> caps the number of entries returned.
        /// 0 (default) means unlimited — every matching document is returned.
        /// When a limit is active, <paramref name="total"/> receives the full
        /// match count so callers can report "showing X of Y results".
        /// </summary>
        public List<PathEntry> Search(string input, char? drive, int limit, out int total)
        {
            total = 0;
            var results = new List<PathEntry>();
            if (string.IsNullOrWhiteSpace(input)) return results;

            string[] words = input.Trim().Split(
                new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);

            var boolQuery = new BooleanQuery();

            foreach (var word in words)
            {
                // *word* — matches anywhere in the path, including mid-word
                boolQuery.Add(
                    new WildcardQuery(new Term(FLD_PATH, "*" + word.ToLowerInvariant() + "*")),
                    Occur.MUST);
            }

            // Scope to drive: require path to start with "c:\" etc.
            if (drive.HasValue)
            {
                boolQuery.Add(
                    new WildcardQuery(new Term(FLD_PATH, char.ToLower(drive.Value) + ":*")),
                    Occur.MUST);
            }

            _searcherManager.MaybeRefresh();
            var searcher = _searcherManager.Acquire();
            try
            {
                // Always collect all hits so we can report the true total,
                // even when the caller only wants the first N results.
                var topDocs = searcher.Search(boolQuery, int.MaxValue);
                total = topDocs.TotalHits;

                int take = (limit > 0 && limit != int.MaxValue)
                    ? Math.Min(limit, topDocs.ScoreDocs.Length)
                    : topDocs.ScoreDocs.Length;
                for (int i = 0; i < take; i++)
                {
                    var doc  = searcher.Doc(topDocs.ScoreDocs[i].Doc);
                    string path = doc.Get(FLD_PATH);
                    string date = doc.Get(FLD_DATE) ?? "0";
                    results.Add(new PathEntry(path, date));
                }
            }
            finally
            {
                _searcherManager.Release(searcher);
            }

            return results;
        }

        /// <summary>
        /// Convenience overload — no limit, no total output.
        /// Keeps existing callers (tests, USN update code) compiling unchanged.
        /// </summary>
        public List<string> Search(string input, char? drive = null)
        {
            int ignored;
            var entries = Search(input, drive, limit: int.MaxValue, out ignored);
            var paths = new List<string>(entries.Count);
            foreach (var entry in entries)
                paths.Add(entry.Path);
            return paths;
        }

        /// <summary>Returns all ready NTFS drives on the system.</summary>
        public static List<DriveInfo> GetNtfsDrives() => MftCrawler.GetNtfsDrives();

        /// <summary>Returns the number of documents currently in the index.</summary>
        public int Count()
        {
            _searcherManager.MaybeRefresh();
            var searcher = _searcherManager.Acquire();
            try   { return searcher.IndexReader.NumDocs; }
            finally { _searcherManager.Release(searcher); }
        }

        // ── Dispose ───────────────────────────────────────────────────────────────

        public void Dispose()
        {
            _searcherManager?.Dispose();
            _writer?.Dispose();
            _directory?.Dispose();
        }
    }

    // ── PathEntry ─────────────────────────────────────────────────────────────
    // Carries a full path and its last-write time (Unix ms as a string) out of
    // the Lucene index. The string representation avoids a long→string conversion
    // at every layer — callers embed it directly into JSON.

    public sealed class PathEntry
    {
        public string Path { get; }
        /// <summary>Last-write time as Unix milliseconds (string), e.g. "1720000000000". "0" if unknown.</summary>
        public string DateMs { get; }
        public PathEntry(string path, string dateMs) { Path = path; DateMs = dateMs; }
    }

    // ── PathAnalyzer ──────────────────────────────────────────────────────────
    // Treats each field value as a single token — identical to KeywordAnalyzer
    // but defined here so we don't need Lucene.Net.Analysis.Common (5 MB).

    internal sealed class PathAnalyzer : Analyzer
    {
        protected override TokenStreamComponents CreateComponents(
            string fieldName, System.IO.TextReader reader)
        {
            var tok = new PathTokenizer(Lucene.Net.Util.AttributeSource.AttributeFactory.DEFAULT_ATTRIBUTE_FACTORY, reader);
            return new TokenStreamComponents(tok, tok);
        }
    }

    internal sealed class PathTokenizer : Tokenizer
    {
        private readonly ICharTermAttribute _termAtt;
        private bool _done;

        public PathTokenizer(Lucene.Net.Util.AttributeSource.AttributeFactory factory, System.IO.TextReader input)
            : base(factory, input)
        {
            _termAtt = AddAttribute<ICharTermAttribute>();
        }

        public override bool IncrementToken()
        {
            if (_done) return false;
            _done = true;
            ClearAttributes();
            var sb  = new System.Text.StringBuilder();
            var buf = new char[256];
            int n;
            while ((n = m_input.Read(buf, 0, buf.Length)) > 0)
                sb.Append(buf, 0, n);
            _termAtt.SetEmpty().Append(sb);
            return true;
        }

        public override void Reset()
        {
            base.Reset();
            _done = false;
        }
    }
}
