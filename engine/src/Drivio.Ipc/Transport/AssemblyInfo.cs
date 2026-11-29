using System.Runtime.CompilerServices;

// The pipe transport, the engine client and the engine server are exercised end to end, over real pipes, by
// the tests of the engine host process; they reach the diagnostics hooks of the transport.
[assembly: InternalsVisibleTo("Drivio.Host.Tests")]
