namespace ExecutionController.Logging;

public sealed class CouchDbOptions
{
    public const string SectionName = "CouchDb";

    /// <summary>COUCHDB_URL — ONE CouchDB instance shared with Backend API (env-vars.md, changed
    /// 16/09/2026 from separate instances). DatabaseName is what keeps the two services apart.</summary>
    public string Url { get; set; } = string.Empty;

    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string DatabaseName { get; set; } = "execution_logs_execution_controller";
}
