using Xunit;

// One test at a time: the handle tests count those of the whole process, and in GitHub Actions one of them counted the
// handles of StuckShellTests, which was still asking for six videos at once (+31 where the limit is 25, 2026-12-27).
[assembly: CollectionBehavior(DisableTestParallelization = true)]
