namespace HandBrake.App.Core.Library.Journal
{
    using System;
    using System.IO;
    using System.Linq;
    using System.Text.Json;

    public sealed class LibraryJournalStore
    {
        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions { WriteIndented = true };

        private readonly string directory;

        private readonly object gate = new object();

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
                if (!File.Exists(path))
                {
                    return new LibraryJournal(libraryId);
                }

                try
                {
                    LibraryJournal journal = JsonSerializer.Deserialize<LibraryJournal>(File.ReadAllText(path), JsonOptions);
                    if (journal == null)
                    {
                        return new LibraryJournal(libraryId);
                    }

                    journal.LibraryId = libraryId;
                    // FIX(review): a corrupt/partial journal may contain null entries; never let that escape Load().
                    journal.Jobs = (journal.Jobs ?? new System.Collections.Generic.List<LibraryJob>()).Where(j => j != null).ToList();
                    foreach (LibraryJob job in journal.Jobs)
                    {
                        job.History = job.History ?? new System.Collections.Generic.List<JobEvent>();
                        job.Verification = job.Verification ?? new VerificationResult();
                    }

                    return journal;
                }
                catch (JsonException)
                {
                    // Never let a corrupt journal stop the app: keep the bytes for diagnosis and start fresh.
                    File.Move(path, path + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss"));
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
