using System.Runtime.ExceptionServices;

namespace Canopy.Compiler;

/// <summary>
/// Gives work a stack on which it can go as deep as a rule is written. A chain of conditions is as many expressions inside of each other as it
/// has conditions, C# allows many hundred, and whoever runs a generator gives it a stack of one or two megabytes, whose end would end the
/// compiler or the editor without a word.
/// </summary>
static class RoomForDepth
{
    /// <summary>Only what is used of it takes memory.</summary>
    const int Bytes = 256 << 20;

    public static T Run<T>(Func<T> work)
    {
        var (result, failure) = (default(T), default(ExceptionDispatchInfo));
        var (culture, shown) = (Thread.CurrentThread.CurrentCulture, Thread.CurrentThread.CurrentUICulture);
        var thread = new Thread(
            () =>
            {
                try
                {
                    result = work();
                }
                catch (Exception e)
                {
                    failure = ExceptionDispatchInfo.Capture(e);
                }
            }, Bytes) { IsBackground = true, Name = "Canopy", CurrentCulture = culture, CurrentUICulture = shown };
        thread.Start();
        thread.Join();
        failure?.Throw();
        return result!;
    }
}
