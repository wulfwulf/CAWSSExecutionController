using Contracts;

namespace ExecutionController.Tests.ExecutionContracts;

public class ExecutionChunkTests
{
    private static readonly byte[] Data = [1, 2, 3];

    [Fact]
    public void TryDecode_EncodedChunk_ReturnsItsRequestIdAndData()
    {
        // Arrange
        var requestId = Guid.NewGuid();
        var message = ExecutionChunk.Encode(requestId, Data);

        // Act
        var decoded = ExecutionChunk.TryDecode(message, out var decodedRequestId, out var decodedData);

        // Assert
        Assert.True(decoded);
        Assert.Equal(requestId, decodedRequestId);
        Assert.Equal(Data, decodedData.ToArray());
    }

    [Fact]
    public void Encode_NoData_IsOnlyTheHeader()
    {
        // Act
        var message = ExecutionChunk.Encode(Guid.NewGuid(), []);

        // Assert
        Assert.Equal(ExecutionChunk.HeaderLength, message.Length);
    }

    [Fact]
    public void TryDecode_MessageShorterThanTheHeader_ReturnsFalse()
    {
        // Arrange
        var message = new byte[ExecutionChunk.HeaderLength - 1];

        // Act
        var decoded = ExecutionChunk.TryDecode(message, out var requestId, out var data);

        // Assert
        Assert.False(decoded);
        Assert.Equal(Guid.Empty, requestId);
        Assert.True(data.IsEmpty);
    }
}
