using ExecutionController.Execution;

namespace ExecutionController.Tests.Fakes;

public sealed class FakeSystemDatabaseAdmin : ISystemDatabaseAdmin
{
    public List<string> ExecutedSql { get; } = [];

    public Func<string, CancellationToken, Task>? OnExecute { get; set; }

    public async Task ExecuteAsync(string sql, CancellationToken ct)
    {
        ExecutedSql.Add(sql);
        if (OnExecute is not null)
        {
            await OnExecute(sql, ct);
        }
    }
}
