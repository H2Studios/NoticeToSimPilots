using NoticeToSimPilots.Core.Geo;
using NoticeToSimPilots.Core.Models;

namespace NoticeToSimPilots.Tests;

public sealed class GeoMathTests
{
    private static void Near(double expected, double actual, double tol)
        => Assert.True(Math.Abs(expected - actual) <= tol, $"expected {expected} +/- {tol}, got {actual}");

    [Fact]
    public void DistanceOneDegreeOfLatitudeIsAbout60Nm()
        => Near(60.04, GeoMath.DistanceNm(0, 0, 1, 0), 0.1);

    [Fact]
    public void DistanceToSamePointIsZero()
        => Assert.Equal(0, GeoMath.DistanceNm(51.5, -0.4, 51.5, -0.4));

    [Fact]
    public void BearingDueNorthIsZero()
        => Near(0, GeoMath.BearingDeg(0, 0, 1, 0), 0.01);

    [Fact]
    public void BearingDueEastIsNinety()
        => Near(90, GeoMath.BearingDeg(0, 0, 0, 1), 0.01);

    [Fact]
    public void BearingDueWestIsNotNegative()
    {
        double b = GeoMath.BearingDeg(0, 0, 0, -1);
        Near(270, b, 0.01);
        Assert.InRange(b, 0, 360);
    }

    [Fact]
    public void DestinationNorthOneNauticalMileMovesOneMinute()
    {
        var p = GeoMath.Destination(0, 0, 0, 1852);
        Near(0.016667, p.Lat, 1e-4);
        Near(0, p.Lon, 1e-9);
    }

    [Fact]
    public void DestinationThenDistanceRoundTripsMetres()
    {
        var p = GeoMath.Destination(51.0, -1.0, 123, 5000);
        Near(5000, GeoMath.DistanceNm(51.0, -1.0, p.Lat, p.Lon) * 1852, 1);
    }

    [Fact]
    public void DestinationLongitudeIsNormalisedToMinus180To180()
    {
        var p = GeoMath.Destination(0, 179.9, 90, 200000);
        Assert.InRange(p.Lon, -180, 180);
        Assert.True(p.Lon < 0, $"expected wrap to negative longitude, got {p.Lon}");
    }

    [Fact]
    public void EglltoLfpgIsBetween185And195Nm()
    {
        double d = GeoMath.DistanceNm(51.4775, -0.4614, 49.0097, 2.5479);
        Assert.InRange(d, 185, 195);
    }

    [Fact]
    public void RunwayEndsAreOppositeAndSpacedByLength()
    {
        var rwy = new Runway("09/27", 0, 0, 90, 3000, 45);
        RunwayEnds ends = rwy.EndPositions();

        Assert.Equal("09", ends.Primary.Designator);
        Assert.Equal("27", ends.Secondary.Designator);
        Assert.True(ends.Primary.Position.Lon < 0, "primary threshold should lie west of centre");
        Assert.True(ends.Secondary.Position.Lon > 0, "secondary threshold should lie east of centre");
        Near(0, ends.Primary.Position.Lat, 1e-4);
        Near(0, ends.Secondary.Position.Lat, 1e-4);
        Near(3000, GeoMath.DistanceNm(ends.Primary.Position.Lat, ends.Primary.Position.Lon,
                                      ends.Secondary.Position.Lat, ends.Secondary.Position.Lon) * 1852, 2);
        Near(90, ends.Primary.HeadingDeg, 1e-9);
        Near(270, ends.Secondary.HeadingDeg, 1e-9);
    }

    [Fact]
    public void RunwayWithoutSlashHasEmptySecondaryName()
    {
        var rwy = new Runway("09", 0, 0, 90, 3000, 45);
        Assert.Equal("", rwy.EndPositions().Secondary.Designator);
    }
}
