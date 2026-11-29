namespace Pwdmgr.Api.Tests;

/// <summary>
/// Concurrency tests fire two requests at once and assert on the exact pair of status codes the
/// advisory locks must produce. Under xUnit's default class-level parallelism on a loaded host
/// (Argon2 verifier gate, connection pool) they flaked in ~1 of 3 full runs while being 100%
/// stable in isolation — the guard is fine, the timing is not. Running the three race classes
/// sequentially costs seconds and removes the noise.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class RaceCollection
{
    public const string Name = "races";
}
