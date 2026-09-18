using System.Runtime.CompilerServices;

// Lets the tests project construct DockerWorkloadExecutor with a fake IExecutionDatabaseProvisioner
// without widening the production (DI-facing) public constructor.
[assembly: InternalsVisibleTo("ExecutionController.Tests")]
