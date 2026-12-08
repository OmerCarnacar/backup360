using Backup360.Core;
using Xunit;

namespace Backup360.Tests;

public class UpdateCheckTests
{
    [Theory]
    [InlineData("2026.12.08.0842", "2026.12.07.1543", true)]
    [InlineData("2026.12.08.0842", "2026.12.08.0842", false)]
    [InlineData("2026.12.07.1543", "2026.12.08.0842", false)]
    [InlineData("2027.1.1.1", "2026.12.31.2359", true)]
    [InlineData(null, "2026.12.08.0842", false)]
    public void Newer_version_is_compared_number_by_number(string? latest, string current, bool newer) =>
        Assert.Equal(newer, UpdateCheck.IsNewer(latest, current));
}
