using Jint;

namespace Easydict.BobPlugin.Runtime;

/// <summary>
/// Drains pending promise jobs in the configured Jint engine.
/// </summary>
internal static class JintCompat
{
    /// <summary>
    /// Drain the engine's promise job queue after every host-to-JS entry so `await` inside a plugin makes progress.
    /// </summary>
    public static void ProcessPendingJobs(Engine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        engine.Advanced.ProcessTasks();
    }
}
