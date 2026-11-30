using Xunit;

namespace Easydict.TranslationService.Tests;

// These fixtures deliberately block provider work on a thread-pool thread until
// the test observes that the calling thread is still responsive. Isolate them
// from other collections so thread-pool contention cannot delay that handshake.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AiRefinementBlockingTestCollection
{
    public const string Name = "AI refinement blocking provider tests";
}
