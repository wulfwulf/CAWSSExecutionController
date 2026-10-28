using System.Text;
using Contracts;
using ExecutionController.Execution;
using ExecutionController.Tests.Fakes;
using ExecutionController.Transport;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ExecutionController.Tests.Transport;

public sealed class ExecutionRequestHandlerTests
{
    private const long OneGigabyte = 1024L * 1024 * 1024;
    private const string Content = "content";

    [Fact]
    public async Task HandleAsync_Start_StartsTheWorkloadAndRepliesAccepted()
    {
        // Arrange
        var sut = CreateSut();
        var requestId = Guid.NewGuid();
        var workloadId = Guid.NewGuid();

        // Act
        var response = await sut.Handler.HandleAsync(StartRequest(requestId, workloadId), CancellationToken.None);

        // Assert
        Assert.Equal(Reply(requestId, ExecutionReplyResult.Accepted), response);
        Assert.Equal([workloadId], sut.Executor.StartCalls.Select(command => command.WorkloadId));
    }

    /// <summary>R.2: no container is created once the output volumes' disk is nearly full.</summary>
    [Fact]
    public async Task HandleAsync_StartWithTooLittleFreeDiskSpace_RepliesInsufficientStorageWithoutStarting()
    {
        // Arrange
        var sut = CreateSut(freeDiskBytes: () => OneGigabyte);

        // Act
        var response = await sut.Handler.HandleAsync(StartRequest(Guid.NewGuid(), Guid.NewGuid()), CancellationToken.None);

        // Assert
        Assert.Equal(ExecutionReplyResult.InsufficientStorage, response!.Reply!.Result);
        Assert.Contains("1.0 GB is free", response.Reply.Detail);
        Assert.Empty(sut.Executor.StartCalls);
    }

    [Fact]
    public async Task HandleAsync_StartWithUnreadableFreeDiskSpace_RepliesDiskSpaceUnknownWithoutStarting()
    {
        // Arrange
        var sut = CreateSut(freeDiskBytes: () => throw new DriveNotFoundException("no such path"));

        // Act
        var response = await sut.Handler.HandleAsync(StartRequest(Guid.NewGuid(), Guid.NewGuid()), CancellationToken.None);

        // Assert
        Assert.Equal(ExecutionReplyResult.DiskSpaceUnknown, response!.Reply!.Result);
        Assert.Empty(sut.Executor.StartCalls);
    }

    /// <summary>Adopting an existing container needs no new disk space, so it isn't refused.</summary>
    [Fact]
    public async Task HandleAsync_AdoptOnlyWithTooLittleFreeDiskSpace_AdoptsInsteadOfStarting()
    {
        // Arrange
        var sut = CreateSut(freeDiskBytes: () => OneGigabyte);
        var requestId = Guid.NewGuid();
        var workloadId = Guid.NewGuid();

        // Act
        var response = await sut.Handler.HandleAsync(StartRequest(requestId, workloadId) with { AdoptOnly = true }, CancellationToken.None);

        // Assert
        Assert.Equal(Reply(requestId, ExecutionReplyResult.Accepted), response);
        Assert.Equal([workloadId], sut.Executor.AdoptCalls.Select(command => command.WorkloadId));
        Assert.Empty(sut.Executor.StartCalls);
    }

    [Fact]
    public async Task HandleAsync_Stop_StopsTheWorkloadAndRepliesAccepted()
    {
        // Arrange
        var sut = CreateSut();
        var requestId = Guid.NewGuid();
        var workloadId = Guid.NewGuid();

        // Act
        var response = await sut.Handler.HandleAsync(new ExecutionMessage(ExecutionMessageType.Stop, requestId, WorkloadId: workloadId), CancellationToken.None);

        // Assert
        Assert.Equal(Reply(requestId, ExecutionReplyResult.Accepted), response);
        Assert.Equal([workloadId], sut.Executor.StopCalls);
    }

    /// <summary>The container is left as it was, so the Backend API can retry.</summary>
    [Fact]
    public async Task HandleAsync_ExecutorThrows_RepliesFailedWithTheReason()
    {
        // Arrange
        const string reason = "Docker unavailable";
        var sut = CreateSut();
        sut.Executor.OnStart = _ => throw new InvalidOperationException(reason);
        var requestId = Guid.NewGuid();

        // Act
        var response = await sut.Handler.HandleAsync(StartRequest(requestId, Guid.NewGuid()), CancellationToken.None);

        // Assert
        Assert.Equal(Reply(requestId, ExecutionReplyResult.Failed, reason), response);
    }

    [Theory]
    [InlineData(ExecutionMessageType.Start)]
    [InlineData(ExecutionMessageType.Stop)]
    [InlineData(ExecutionMessageType.Output)]
    [InlineData(ExecutionMessageType.Logs)]
    [InlineData("pause")]
    public async Task HandleAsync_RequestMissingWhatItNeeds_RepliesFailed(string type)
    {
        // Arrange
        var sut = CreateSut();

        // Act
        var response = await sut.Handler.HandleAsync(new ExecutionMessage(type, Guid.NewGuid()), CancellationToken.None);

        // Assert
        Assert.Equal(ExecutionReplyResult.Failed, response!.Reply!.Result);
    }

    [Fact]
    public async Task HandleAsync_RequestWithoutARequestId_AnswersNothing()
    {
        // Arrange
        var sut = CreateSut();

        // Act
        var response = await sut.Handler.HandleAsync(new ExecutionMessage(ExecutionMessageType.Stop, WorkloadId: Guid.NewGuid()), CancellationToken.None);

        // Assert
        Assert.Null(response);
        Assert.Empty(sut.Executor.StopCalls);
    }

    /// <summary>US 4.7: "not-found" whether nothing is stored yet or any more; the Backend API tells these apart.</summary>
    [Theory]
    [InlineData(ExecutionMessageType.Output)]
    [InlineData(ExecutionMessageType.Logs)]
    public async Task HandleAsync_DownloadOfNothingStored_RepliesNotFound(string type)
    {
        // Arrange
        var sut = CreateSut();
        var requestId = Guid.NewGuid();

        // Act
        var response = await sut.Handler.HandleAsync(new ExecutionMessage(type, requestId, WorkloadId: Guid.NewGuid()), CancellationToken.None);

        // Assert
        Assert.Equal(Reply(requestId, ExecutionReplyResult.NotFound), response);
    }

    [Theory]
    [InlineData(ExecutionMessageType.Output)]
    [InlineData(ExecutionMessageType.Logs)]
    public async Task HandleAsync_ReadAfterADownloadWasFound_SendsTheContent(string type)
    {
        // Arrange
        var sut = CreateSut();
        var workloadId = Guid.NewGuid();
        sut.OutputStore.Outputs[workloadId] = Content;
        sut.OutputStore.Logs[workloadId] = Content;
        var requestId = Guid.NewGuid();
        await sut.Handler.HandleAsync(new ExecutionMessage(type, requestId, WorkloadId: workloadId), CancellationToken.None);

        // Act
        var response = await sut.Handler.HandleAsync(ReadRequest(requestId), CancellationToken.None);

        // Assert
        Assert.Equal(Content, Encoding.UTF8.GetString(DataOf(response, requestId)));
    }

    [Fact]
    public async Task HandleAsync_ReadPastTheEnd_SendsAnEmptyChunk()
    {
        // Arrange
        var sut = CreateSut();
        var requestId = await OpenOutputAsync(sut, Content);
        await sut.Handler.HandleAsync(ReadRequest(requestId), CancellationToken.None);

        // Act
        var response = await sut.Handler.HandleAsync(ReadRequest(requestId), CancellationToken.None);

        // Assert
        Assert.Empty(DataOf(response, requestId));
    }

    [Fact]
    public async Task HandleAsync_ReadOfACancelledDownload_SendsAnEmptyChunk()
    {
        // Arrange
        var sut = CreateSut();
        var requestId = await OpenOutputAsync(sut, Content);
        var cancelResponse = await sut.Handler.HandleAsync(new ExecutionMessage(ExecutionMessageType.Cancel, requestId), CancellationToken.None);

        // Act
        var response = await sut.Handler.HandleAsync(ReadRequest(requestId), CancellationToken.None);

        // Assert
        Assert.Null(cancelResponse);
        Assert.Empty(DataOf(response, requestId));
    }

    [Fact]
    public async Task HandleAsync_ReadOfADownloadWhoseWriterFailed_RepliesFailed()
    {
        // Arrange
        var sut = CreateSut();
        var workloadId = Guid.NewGuid();
        sut.OutputStore.FailingWorkloads.Add(workloadId);
        var requestId = Guid.NewGuid();
        await sut.Handler.HandleAsync(new ExecutionMessage(ExecutionMessageType.Output, requestId, WorkloadId: workloadId), CancellationToken.None);

        // Act
        var response = await sut.Handler.HandleAsync(ReadRequest(requestId), CancellationToken.None);

        // Assert
        Assert.Equal(Reply(requestId, ExecutionReplyResult.Failed, FakeWorkloadOutputStore.FailureMessage), response);
    }

    [Fact]
    public async Task HandleAsync_DownloadUnderARequestIdInUse_RepliesFailedAndKeepsTheFirst()
    {
        // Arrange
        var sut = CreateSut();
        var requestId = await OpenOutputAsync(sut, Content);
        var workloadId = Guid.NewGuid();
        sut.OutputStore.Logs[workloadId] = "other";

        // Act
        var response = await sut.Handler.HandleAsync(new ExecutionMessage(ExecutionMessageType.Logs, requestId, WorkloadId: workloadId), CancellationToken.None);

        // Assert
        Assert.Equal(ExecutionReplyResult.Failed, response!.Reply!.Result);
        Assert.Equal(Content, Encoding.UTF8.GetString(DataOf(await sut.Handler.HandleAsync(ReadRequest(requestId), CancellationToken.None), requestId)));
    }

    /// <summary>A download a request opens after its connection ended would never be read or ended.</summary>
    [Fact]
    public async Task HandleAsync_DownloadAfterDisposal_RepliesFailed()
    {
        // Arrange
        var sut = CreateSut();
        var workloadId = Guid.NewGuid();
        sut.OutputStore.Outputs[workloadId] = Content;
        await sut.Handler.DisposeAsync();

        // Act
        var response = await sut.Handler.HandleAsync(new ExecutionMessage(ExecutionMessageType.Output, Guid.NewGuid(), WorkloadId: workloadId), CancellationToken.None);

        // Assert
        Assert.Equal(ExecutionReplyResult.Failed, response!.Reply!.Result);
    }

    [Fact]
    public async Task DisposeAsync_OpenDownload_EndsIt()
    {
        // Arrange
        var sut = CreateSut();
        var requestId = await OpenOutputAsync(sut, Content);

        // Act
        await sut.Handler.DisposeAsync();

        // Assert
        Assert.Empty(DataOf(await sut.Handler.HandleAsync(ReadRequest(requestId), CancellationToken.None), requestId));
    }

    private sealed record Sut(ExecutionRequestHandler Handler, FakeWorkloadExecutor Executor, FakeWorkloadOutputStore OutputStore);

    private static Sut CreateSut(Func<long>? freeDiskBytes = null)
    {
        var executor = new FakeWorkloadExecutor();
        var outputStore = new FakeWorkloadOutputStore();
        var readFreeDiskBytes = freeDiskBytes ?? (() => long.MaxValue);
        var handler = new ExecutionRequestHandler(
            new WorkloadStarter(
                executor,
                new ExecutionWindowScheduler(executor, TimeProvider.System, new FakeWorkloadProgressReader(),
                    Options.Create(new ExecutionWindowSchedulerOptions()), NullLogger<ExecutionWindowScheduler>.Instance),
                new DiskSpaceGuard(Options.Create(new DiskSpaceGuardOptions { ReadRetryDelayMilliseconds = 0 }),
                    NullLogger<DiskSpaceGuard>.Instance, _ => readFreeDiskBytes())),
            executor,
            outputStore,
            NullLogger<ExecutionRequestHandler>.Instance);
        return new Sut(handler, executor, outputStore);
    }

    private static async Task<Guid> OpenOutputAsync(Sut sut, string content)
    {
        var workloadId = Guid.NewGuid();
        sut.OutputStore.Outputs[workloadId] = content;
        var requestId = Guid.NewGuid();
        await sut.Handler.HandleAsync(new ExecutionMessage(ExecutionMessageType.Output, requestId, WorkloadId: workloadId), CancellationToken.None);
        return requestId;
    }

    private static byte[] DataOf(ExecutionResponse? response, Guid requestId)
    {
        Assert.True(ExecutionChunk.TryDecode(response!.Chunk!, out var chunkRequestId, out var data));
        Assert.Equal(requestId, chunkRequestId);
        return data.ToArray();
    }

    private static ExecutionMessage ReadRequest(Guid requestId) => new(ExecutionMessageType.Read, requestId);

    private static ExecutionResponse Reply(Guid requestId, string result, string? detail = null) =>
        new(new ExecutionMessage(ExecutionMessageType.Reply, requestId, Result: result, Detail: detail), Chunk: null);

    private static ExecutionMessage StartRequest(Guid requestId, Guid workloadId, int startsInHours = 0) =>
        new(ExecutionMessageType.Start, requestId, Command: new StartCommand(
            workloadId, "example/workload:latest", VCpu: 0.5m, RamMb: 512,
            ExecutionWindows: [new ExecutionWindow(DateTimeOffset.UtcNow.AddHours(startsInHours), DateTimeOffset.UtcNow.AddHours(startsInHours + 1))]));
}
