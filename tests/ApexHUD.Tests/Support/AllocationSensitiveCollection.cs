namespace ApexHUD.Tests.Support;

/// <summary>
/// Test classes that assert an exact allocation count with
/// <see cref="System.GC.GetAllocatedBytesForCurrentThread"/> (for example "0 bytes per frame").
/// In a parallel run the counter picked up a few bytes from work outside the code under test
/// (1 failure in 8 full runs on main, 5 in 6 with TEL-01; 10/10 alone, 4/4 in a serial run).
/// xUnit runs a collection with <c>DisableParallelization = true</c> on its own, after the
/// parallel collections, so the assertions stay exactly as written (DL-020, QA-12).
/// </summary>
/// <remarks>
/// Usage: <c>[Collection("AllocationSensitive")]</c> on every phase 3 test class that measures
/// allocations. Phase 2 tests are not changed.
/// </remarks>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AllocationSensitiveCollection
{
    public const string Name = "AllocationSensitive";
}
