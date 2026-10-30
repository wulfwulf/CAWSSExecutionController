namespace ExecutionController.Tests.Fakes;

/// <summary>A temporary directory laid out like the host's <c>/sys/devices/virtual/powercap/intel-rapl</c>,
/// deleted on dispose.</summary>
public sealed class TemporaryRaplZones : IDisposable
{
    public const long DefaultMaxRangeMicrojoules = 262_143_328_850;

    public string RaplPath { get; } = Path.Combine(Path.GetTempPath(), $"rapl-tests-{Guid.NewGuid()}");

    /// <summary>Writes a zone's name, energy counter and range.</summary>
    /// <param name="zone">The zone's directory below <see cref="RaplPath"/>. On the host they are named e.g.
    /// <c>intel-rapl:1</c>, but Windows doesn't allow ':' in a path, so the tests use e.g. <c>intel-rapl-1</c>;
    /// zones are found by their name file, not their directory.</param>
    public void WriteZone(string zone, string name, long energyMicrojoules, long maxRangeMicrojoules = DefaultMaxRangeMicrojoules)
    {
        var directory = Path.Combine(RaplPath, zone);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "name"), $"{name}\n");
        File.WriteAllText(Path.Combine(directory, "max_energy_range_uj"), $"{maxRangeMicrojoules}\n");
        WriteEnergy(zone, energyMicrojoules);
    }

    public void WriteEnergy(string zone, long energyMicrojoules) =>
        File.WriteAllText(Path.Combine(RaplPath, zone, "energy_uj"), $"{energyMicrojoules}\n");

    public void DeleteEnergy(string zone) => File.Delete(Path.Combine(RaplPath, zone, "energy_uj"));

    public void Dispose()
    {
        if (Directory.Exists(RaplPath))
        {
            Directory.Delete(RaplPath, recursive: true);
        }
    }
}
