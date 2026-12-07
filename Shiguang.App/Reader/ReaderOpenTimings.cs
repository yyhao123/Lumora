namespace Shiguang.App.Reader;

/// <summary>
/// Cold-open pagination timings (design §3.4 instrumentation):
/// t0 = open requested, t1 = chapter text ready, t2 = first page
/// produced, t3 = current chapter fully paginated. All values are
/// elapsed time since t0. Device numbers come from the user's
/// acceptance round; the values measured in this VM are reference
/// values only (recorded in the B2 delivery report).
/// </summary>
public sealed record ReaderOpenTimings(
    TimeSpan TextReady,
    TimeSpan FirstPageReady,
    TimeSpan ChapterComplete);
