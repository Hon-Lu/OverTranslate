using System.Collections.Concurrent;

namespace OverTranslate.Services.Ocr;

/// <summary>
/// One long-lived thread the detector's post-processing — the library's own, which finds the boxes in
/// the model's map — is run on, whichever thread the detection came from.
/// </summary>
/// <remarks>
/// <para>The library's contour search takes a working array of one int per map pixel from the shared
/// array pool: 6 MB and more for a realtime block, on the large object heap. The pool keeps an array
/// given back in a slot of the thread that gave it back, and only that thread finds it there. A
/// detection runs on whichever pool thread its task landed on, so nearly every one landed on a thread
/// whose slot was empty and the pool allocated afresh: about 2 MB a second on a live overlay, which
/// is what was left on that heap once the detector's input stopped being allocated (see
/// <see cref="DetectorInputTensor"/>), and enough to keep it climbing until a full collection.</para>
///
/// <para>Run on one thread, every search finds the array the one before it gave back. The steps are
/// the library's, unchanged, so the boxes are too. Detections that overlap — two regions, or the
/// gate beside a read — take turns here; this part is a few milliseconds of the detection.</para>
/// </remarks>
internal static class DetectorPostProcessThread
{
    private static readonly BlockingCollection<Action> Work = [];
    private static readonly Thread Worker = StartWorker();

    /// <summary>Whether the caller is on the thread; for tests.</summary>
    internal static bool IsCurrent => Thread.CurrentThread == Worker;

    /// <summary>Runs <paramref name="step"/> on the thread and waits for it; what it throws is thrown here.</summary>
    public static T Run<T>(Func<T> step)
    {
        if (IsCurrent) return step();

        using var done = new ManualResetEventSlim();
        T result = default!;
        Exception? failure = null;
        Work.Add(() =>
        {
            try { result = step(); }
            catch (Exception ex) { failure = ex; }
            finally { done.Set(); }
        });
        done.Wait();
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        return result;
    }

    private static Thread StartWorker()
    {
        var thread = new Thread(() =>
        {
            foreach (var step in Work.GetConsumingEnumerable()) step();
        })
        {
            IsBackground = true,
            Name = "OCR detector post-processing",
        };
        thread.Start();
        return thread;
    }
}
