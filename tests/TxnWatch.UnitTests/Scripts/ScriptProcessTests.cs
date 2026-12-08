namespace TxnWatch.UnitTests.Scripts;

/// <summary>
/// The collection of every test that runs a script in its own PowerShell process (trait Category=Scripts). Between
/// them they start about 25 PowerShell processes and dozens of git processes within seconds. Run in parallel with the
/// rest of the unit tests on Windows, that load starved the in-process HEC TLS tests: the handshake took longer than
/// the sink's 5-second connect timeout, so the expected certificate-name refusal became a timeout
/// (HecTlsAndMaskingTests failed in 5 of 5 full runs, SplunkSinkNeverBlocksTests once; 0 of 3 runs failed without the
/// script tests). Without parallelisation, xUnit runs this collection after every parallel test, on its own.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ScriptProcessTests
{
    public const string Name = "Script processes (run after the parallel tests)";
}
