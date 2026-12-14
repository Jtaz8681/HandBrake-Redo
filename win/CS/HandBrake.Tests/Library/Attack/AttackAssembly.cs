namespace HandBrake.Tests.Library.Attack
{
    using Xunit;

    /// <summary>
    /// Attack tests create/delete links, lock files and change POSIX permissions. Instead of switching off parallelisation for
    /// the whole assembly they run in this one collection with DisableParallelization, so they execute one after another
    /// (and never alongside the unit-test collections): deterministic evidence, unit tests still run in parallel.
    /// Every attack test class carries [Collection("Attack")].
    /// </summary>
    [CollectionDefinition("Attack", DisableParallelization = true)]
    public sealed class AttackCollection
    {
    }
}
