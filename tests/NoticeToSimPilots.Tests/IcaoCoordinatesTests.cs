using NoticeToSimPilots.Core.Geo;
using NoticeToSimPilots.Core.Parsing;

namespace NoticeToSimPilots.Tests;

public sealed class IcaoCoordinatesTests
{
    private const double Tol = 1e-4;

    private static void AssertPoint(GeoPoint? actual, double lat, double lon)
    {
        Assert.NotNull(actual);
        Assert.True(Math.Abs(actual.Value.Lat - lat) <= Tol, $"lat expected {lat}, got {actual.Value.Lat}");
        Assert.True(Math.Abs(actual.Value.Lon - lon) <= Tol, $"lon expected {lon}, got {actual.Value.Lon}");
    }

    [Theory]
    [InlineData("5128N00028W", 51.46667, -0.46667)]
    [InlineData("512745N 0002740W", 51.46250, -0.46111)]
    [InlineData("540713N 0031159W", 54.12028, -3.19972)]
    [InlineData("534534.78N 0030006.26W", 53.75966, -3.00174)]
    [InlineData("513000N0002800W", 51.5, -0.46667)]
    public void ParseAcceptsSupportedFormats(string text, double lat, double lon)
        => AssertPoint(IcaoCoordinates.Parse(text), lat, lon);

    [Theory]
    [InlineData("")]
    [InlineData("5130N")]
    [InlineData("9930N00028W")]
    [InlineData("5161N00028W")]
    [InlineData("abc")]
    public void ParseRejectsMalformedInput(string text)
    {
        Assert.Null(IcaoCoordinates.Parse(text));
        Assert.Empty(IcaoCoordinates.FindAll(text));
    }

    [Fact]
    public void FindAllFindsSingleCoordinateInRemarks()
    {
        var points = IcaoCoordinates.FindAll(
            "LIT CRANE OPR 522745N 0014232W (67 DEG MAG 2829M FM BIRMINGHAM ARP) MAX HGT 164FT AGL");
        Assert.Single(points);
        AssertPoint(points[0], 52.4625, -1.70889);
    }

    [Fact]
    public void FindAllFindsPolygonVertices()
    {
        var points = IcaoCoordinates.FindAll("512745N 0002740W - 512745N 0002736W - 512743N 0002736W");
        Assert.Equal(3, points.Count);
    }

    [Fact]
    public void FindAllDoesNotMatchInsideLongerDigitRun()
    {
        Assert.Empty(IcaoCoordinates.FindAll("12345130N00028W"));
    }

    [Fact]
    public void ParseQLineReadsCentreAndRadius()
    {
        var result = IcaoCoordinates.ParseQLine("4505N00736E005");
        Assert.NotNull(result);
        AssertPoint(result.Value.Centre, 45.08333, 7.6);
        Assert.Equal(5, result.Value.RadiusNm);
    }

    [Fact]
    public void FindInQLineReadsQLineFromFullNotam()
    {
        const string text = "C0184/25 NOTAMN\nQ) LIMM/QFAXX/IV/NBO/A /000/999/4505N00736E005\nA) LIMA B) 2503181200 C) 2503211530\nE) TEST";
        var result = IcaoCoordinates.FindInQLine(text);
        Assert.NotNull(result);
        AssertPoint(result.Value.Centre, 45.08333, 7.6);
        Assert.Equal(5, result.Value.RadiusNm);
    }

    [Fact]
    public void FindInQLineReturnsNullWithoutQLine()
    {
        Assert.Null(IcaoCoordinates.FindInQLine("no q line here"));
    }
}
