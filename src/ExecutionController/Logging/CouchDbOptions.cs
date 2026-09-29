namespace ExecutionController.Logging;

public sealed class CouchDbOptions
{
    public const string SectionName = "CouchDb";

    /// <summary>COUCHDB_URL, the instance shared with Backend API. DatabaseName separates the services.</summary>
    public string Url { get; set; } = string.Empty;

    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string DatabaseName { get; set; } = "execution_logs_execution_controller";
}
