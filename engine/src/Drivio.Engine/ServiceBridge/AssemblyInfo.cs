using System.Runtime.CompilerServices;

// The service bridge is tested together with the service it talks to: the tests of the service run the
// bridge against an in-process service over real pipes and reach the bridge's test seams.
[assembly: InternalsVisibleTo("Drivio.Service.Tests")]
