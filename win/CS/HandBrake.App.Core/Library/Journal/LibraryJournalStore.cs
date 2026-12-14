namespace HandBrake.App.Core.Library.Journal
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Text.Json;

    /// <summary>
    /// Reads and writes the per-library journal. Loading is fail-stop (Wave 2 review): a journal that exists but cannot
    /// be read (permissions, sharing violation, a directory in its place) throws <see cref="InvalidOperationException"/>
    /// so that Start() refuses to run that library, instead of returning an empty journal and re-processing (re-encoding)
    /// every file in it. Only a missing file, and a file that is valid JSON but corrupt in content (set aside as
    /// ".corrupt-*"), yield a fresh journal.
    /// </summary>
    public sealed class LibraryJournalStore
    {
        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions { WriteIndented = true };

        private readonly string directory;

        private readonly object gate = new object();

        private int corruptCounter;

        public LibraryJournalStore(string directory)
        {
            this.directory = directory;
        }

        public string Directory => this.directory;

        public string GetJournalPath(Guid libraryId) => Path.Combine(this.directory, libraryId.ToString("N") + ".journal.json");

        public string GetSnapshotPath(Guid libraryId) => Path.Combine(this.directory, libraryId.ToString("N") + ".scan.json");

        public LibraryJournal Load(Guid libraryId)
        {
            lock (this.gate)
            {
                string path = this.GetJournalPath(libraryId);
                if (System.IO.Directory.Exists(path))
                {
                    // File.Exists reports false for a directory, which made this indistinguishable from "no journal".
                    throw new InvalidOperationException("Journal path is a directory: " + path);
                }

                string json;
                try
                {
                    // Not File.Exists + ReadAllText: File.Exists swallows permission errors, so an unreadable journal
                    // folder looked like a new library. The open call itself tells "missing" from "unreadable".
                    json = File.ReadAllText(path);
                }
                catch (Exception e) when (e is FileNotFoundException || e is DirectoryNotFoundException)
                {
                    return new LibraryJournal(libraryId);   // first run for this library
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    throw new InvalidOperationException("Journal could not be read: " + path, e);
                }

                try
                {
                    LibraryJournal journal = JsonSerializer.Deserialize<LibraryJournal>(json, JsonOptions);
                    if (journal == null)
                    {
                        return new LibraryJournal(libraryId);
                    }

                    journal.LibraryId = libraryId;
                    // FIX(review): a corrupt/partial journal may contain null entries; never let that escape Load().
                    journal.Jobs = (journal.Jobs ?? new List<LibraryJob>()).Where(j => j != null).ToList();
                    foreach (LibraryJob job in journal.Jobs)
                    {
                        job.History = (job.History ?? new List<JobEvent>()).Where(h => h != null).ToList();
                        job.Verification = job.Verification ?? new VerificationResult();
                    }

                    return journal;
                }
                catch (JsonException)
                {
                    // Never let a corrupt journal stop the app: keep the bytes for diagnosis and start fresh. The suffix
                    // carries milliseconds plus a counter so that two breakages of the same journal within one second
                    // are both preserved instead of colliding on the same name.
                    string aside = path + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture)
                        + "-" + (++this.corruptCounter).ToString(CultureInfo.InvariantCulture);
                    try
                    {
                        File.Move(path, aside);
                    }
                    catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                    {
                        throw new InvalidOperationException("Journal is corrupt and could not be set aside: " + path, e);
                    }

                    return new LibraryJournal(libraryId);
                }
            }
        }

        public void Save(LibraryJournal journal)
        {
            lock (this.gate)
            {
                AtomicFile.WriteAllText(this.GetJournalPath(journal.LibraryId), JsonSerializer.Serialize(journal, JsonOptions));
            }
        }

        public void Delete(Guid libraryId)
        {
            lock (this.gate)
            {
                foreach (string path in new[] { this.GetJournalPath(libraryId), this.GetSnapshotPath(libraryId) })
                {
                    if (File.Exists(path))
                    {
                        File.Delete(path);
                    }
                }
            }
        }
    }
}
