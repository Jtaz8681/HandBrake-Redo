using Xunit;

// Attack tests create/delete links and lock files; keep them sequential for deterministic evidence.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
