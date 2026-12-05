using GridSight.Core;
using Xunit;

namespace GridSight.Tests;

public sealed class GridSightJobOptionsTests
{
    [Fact]
    public void ValidVectorJobHasNoValidationErrors()
    {
        var options = new GridSightJobOptions { CorridorPath = "corridor.geojson", VegetationPath = "vegetation.geojson" };
        Assert.Empty(options.Validate());
    }

    [Fact]
    public void ValidPointCloudJobHasNoValidationErrors()
    {
        var options = new GridSightJobOptions { CorridorPath = "corridor.geojson", PointCloudPath = "vegetation.las" };
        Assert.Empty(options.Validate());
    }

    [Fact]
    public void JobRequiresExactlyOneInputDataset()
    {
        var options = new GridSightJobOptions { CorridorPath = "corridor.geojson" };
        Assert.Contains(options.Validate(), error => error.Contains("exactly one"));
    }

    [Fact]
    public void JobRejectsBothInputDatasetTypes()
    {
        var options = new GridSightJobOptions { CorridorPath = "corridor.geojson", VegetationPath = "vegetation.geojson", PointCloudPath = "vegetation.las" };
        Assert.Contains(options.Validate(), error => error.Contains("exactly one"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void JobRejectsInvalidBufferDistance(double bufferMeters)
    {
        var options = new GridSightJobOptions { CorridorPath = "corridor.geojson", VegetationPath = "vegetation.geojson", BufferMeters = bufferMeters };
        Assert.Contains(options.Validate(), error => error.Contains("BufferMeters"));
    }

    [Fact]
    public void JobRejectsInvalidGroundReferenceSettings()
    {
        var options = new GridSightJobOptions { CorridorPath = "corridor.geojson", PointCloudPath = "vegetation.las", GroundClass = 300, GroundSearchDistance = 0 };
        var errors = options.Validate();
        Assert.Contains(errors, error => error.Contains("GroundClass"));
        Assert.Contains(errors, error => error.Contains("GroundSearchDistance"));
    }

    [Fact]
    public void JobRejectsInvalidPointCloudSettings()
    {
        var options = new GridSightJobOptions { CorridorPath = "corridor.geojson", PointCloudPath = "vegetation.las", ChunkSize = 0, VegetationClasses = [3, 3, 300] };
        var errors = options.Validate();
        Assert.Contains(errors, error => error.Contains("ChunkSize"));
        Assert.Contains(errors, error => error.Contains("VegetationClasses"));
    }
}
