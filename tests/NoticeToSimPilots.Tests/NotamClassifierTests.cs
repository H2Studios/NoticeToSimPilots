// Tests for the NotamClassifier component, using real UK NOTAM texts.
using NoticeToSimPilots.Core.Models;
using NoticeToSimPilots.Core.Parsing;

namespace NoticeToSimPilots.Tests;

public sealed class NotamClassifierTests
{
    private const double PosTol = 1e-3;
    private const double HeightTol = 0.05;

    private static Notam Make(string message = "", IReadOnlyList<AffectedElement>? affected = null,
        string? qcode = null, MapCircle? location = null, string? icaoMessage = null) =>
        new("t", "A0001/26", "EGLL", message, icaoMessage, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            null, false, false, qcode, affected ?? [], location);

    private static void AssertNear(double expected, double actual, double tol) =>
        Assert.True(Math.Abs(expected - actual) <= tol, $"expected {expected}, got {actual}");

    private static void AssertPosition(ClassifiedNotam c, double lat, double lon)
    {
        Assert.NotNull(c.Obstacle);
        AssertNear(lat, c.Obstacle!.Lat, PosTol);
        AssertNear(lon, c.Obstacle.Lon, PosTol);
    }

    // Heathrow crane: polygon of five points with a closing repeat of the first.
    [Fact]
    public void HeathrowCranePolygonIsAveragedAndLitWithHeight()
    {
        var c = NotamClassifier.Classify(Make(
            "LIT CRANE OPR WI AREA BOUNDED BY: 512745N 0002740W - 512745N 0002736W - 512743N 0002736W - " +
            "512743N 0002740W - 512745N 0002740W (HEATHROW). MAX HGT 92FT AGL/ 171FT AMSL. NO CRANE OPR IN LVP. " +
            "NO APCH OR DEP TO OR FROM RWY 09R/27L WILL TAKE PLACE WHEN CRANE IS OPR. CRANE REF 2026091783",
            qcode: "QOBCE"));
        Assert.Equal(NotamKind.Obstacle, c.Kind);
        Assert.Equal(PlaceStatus.Placeable, c.Status);
        AssertPosition(c, 51.46222, -0.46056);
        AssertNear(92, c.Obstacle!.HeightFt!.Value, HeightTol);
        Assert.True(c.Obstacle.Lit);
        Assert.Null(c.RunwayId);
    }

    [Fact]
    public void CrawlerCraneIgnoresDistanceInMetres()
    {
        var c = NotamClassifier.Classify(Make(
            "LIT CRAWLER CRANE OPR 522745N 0014232W (67 DEG MAG 2829M FM BIRMINGHAM ARP) " +
            "MAX HGT 164FT AGL / 487FT AMSL"));
        Assert.Equal(NotamKind.Obstacle, c.Kind);
        Assert.Equal(PlaceStatus.Placeable, c.Status);
        AssertPosition(c, 52.46250, -1.70889);
        AssertNear(164, c.Obstacle!.HeightFt!.Value, HeightTol);
        Assert.True(c.Obstacle.Lit);
    }

    [Fact]
    public void MobileCraneWithoutLightWordHasUnknownLight()
    {
        var c = NotamClassifier.Classify(Make(
            "MOBILE CRAWLER CRANE OPR WI 0.1 NM RADIUS OF 540713N 0031159W (104.29 DEG MAG 2.34NM FM WALNEY ARP) " +
            "MAX HGT 190FT AMSL, 150FT AGL."));
        Assert.Equal(NotamKind.Obstacle, c.Kind);
        AssertPosition(c, 54.12028, -3.19972);
        AssertNear(150, c.Obstacle!.HeightFt!.Value, HeightTol);
        Assert.Null(c.Obstacle.Lit);
    }

    [Fact]
    public void TemporaryCraneUsesAglHeightNotAmsl()
    {
        var c = NotamClassifier.Classify(Make(
            "TEMPORARY CRANE OPR PSN 534534.78N 0030006.26W (BLACKPOOL). MAX HGT 106FT AMSL 88FT AGL."));
        Assert.Equal(NotamKind.Obstacle, c.Kind);
        AssertPosition(c, 53.75966, -3.00174);
        AssertNear(88, c.Obstacle!.HeightFt!.Value, HeightTol);
    }

    [Fact]
    public void AmslOnlyHeightGivesNullHeight()
    {
        var c = NotamClassifier.Classify(Make("TOWER 520000N 0010000W MAX HGT 190FT AMSL"));
        Assert.Equal(NotamKind.Obstacle, c.Kind);
        Assert.Equal(PlaceStatus.Placeable, c.Status);
        Assert.Null(c.Obstacle!.HeightFt);
    }

    [Fact]
    public void RunwayClosedWithSingleRunway()
    {
        var c = NotamClassifier.Classify(Make("RWY 08 CLSD, TWY ALPHA REMAINS AVBL"));
        Assert.Equal(NotamKind.RunwayClosed, c.Kind);
        Assert.Equal("08", c.RunwayId);
        Assert.Equal(PlaceStatus.Placeable, c.Status);
        Assert.Null(c.Obstacle);
    }

    [Fact]
    public void RunwayClosedTakesFirstClosedRunwayOnly()
    {
        var c = NotamClassifier.Classify(Make("RWY 08R/26L CLSD. RWY 08L/26R IN USE 2310-0550. LIGHTS FOR CLSD"));
        Assert.Equal(NotamKind.RunwayClosed, c.Kind);
        Assert.Equal("08R/26L", c.RunwayId);
    }

    [Theory]
    [InlineData("RWY 04/22 CLSD DUE MAINT", "04/22")]
    [InlineData("RWY 03L/21R CLSD DUE VEHICLE ACTIVITY", "03L/21R")]
    public void RunwayClosedKeepsBothEnds(string message, string runway)
    {
        var c = NotamClassifier.Classify(Make(message));
        Assert.Equal(NotamKind.RunwayClosed, c.Kind);
        Assert.Equal(runway, c.RunwayId);
    }

    [Fact]
    public void RunwayClosedToFixedWingIsNotAClosure()
    {
        var c = NotamClassifier.Classify(Make("RWY 18/36 CLOSED TO FIXED-WING ACFT."));
        Assert.Equal(NotamKind.Other, c.Kind);
        Assert.Equal(PlaceStatus.ListOnly, c.Status);
        Assert.Null(c.RunwayId);
    }

    [Fact]
    public void RunwayNotAvailableBelowHeightIsListOnly()
    {
        var c = NotamClassifier.Classify(Make("RWY 04 NOT AVBL BELOW 4500FT IN SECTOR"));
        Assert.Equal(NotamKind.Other, c.Kind);
        Assert.Equal(PlaceStatus.ListOnly, c.Status);
    }

    [Fact]
    public void TaxiwayClosureIsListOnly()
    {
        var c = NotamClassifier.Classify(Make("TWY A NORTH CLSD BTN TWY C AND TWY E."));
        Assert.Equal(NotamKind.TaxiwayClosed, c.Kind);
        Assert.Equal(PlaceStatus.ListOnly, c.Status);
        Assert.Equal("Taxiway closures are listed only in this version", c.Reason);
    }

    [Fact]
    public void IlsUnserviceableIsOther()
    {
        var c = NotamClassifier.Classify(Make("ILS RWY 27L U/S."));
        Assert.Equal(NotamKind.Other, c.Kind);
        Assert.Equal(PlaceStatus.ListOnly, c.Status);
    }

    [Fact]
    public void AffectedRunwayHintGivesRunwayClosed()
    {
        var c = NotamClassifier.Classify(Make("CLOSED FOR WORKS",
            [new AffectedElement("RUNWAY", "09R/27L", "CLOSED")]));
        Assert.Equal(NotamKind.RunwayClosed, c.Kind);
        Assert.Equal("09R/27L", c.RunwayId);
    }

    [Fact]
    public void AffectedRunwayHintWithTwoDigitPairGivesRunwayId()
    {
        var c = NotamClassifier.Classify(Make("CLOSED FOR WORKS", [new AffectedElement("RUNWAY", "11/29", "CLOSED")]));
        Assert.Equal(NotamKind.RunwayClosed, c.Kind);
        Assert.Equal("11/29", c.RunwayId);
    }

    [Fact]
    public void AffectedTaxiwayHintGivesTaxiwayClosed()
    {
        var c = NotamClassifier.Classify(Make("WORK IN PROGRESS",
            [new AffectedElement("TAXIWAY", "A", "CLOSED")]));
        Assert.Equal(NotamKind.TaxiwayClosed, c.Kind);
        Assert.Equal(PlaceStatus.ListOnly, c.Status);
    }

    [Fact]
    public void CraneWithNoCoordinatesAnywhereHasNoPosition()
    {
        var c = NotamClassifier.Classify(Make("CRANE OPR NR THRESHOLD RWY 27L"));
        Assert.Equal(NotamKind.Obstacle, c.Kind);
        Assert.Equal(PlaceStatus.NoPosition, c.Status);
        Assert.Null(c.Obstacle);
        Assert.Equal("Obstacle with no usable position", c.Reason);
    }

    [Fact]
    public void CraneUsesProviderLocationWhenTextHasNoCoordinates()
    {
        var c = NotamClassifier.Classify(Make("CRANE OPR NR THRESHOLD RWY 27L", location: new MapCircle(51.5, -0.4, 0.1)));
        Assert.Equal(PlaceStatus.Placeable, c.Status);
        AssertPosition(c, 51.5, -0.4);
    }

    [Fact]
    public void CraneUsesQLineCentreWhenNoLocation()
    {
        var c = NotamClassifier.Classify(Make("CRANE OPR NR THRESHOLD RWY 27L",
            icaoMessage: "Q) EGTT/QOBCE/IV/M/AE/000/002/5128N00028W001\nA) EGLL"));
        Assert.Equal(PlaceStatus.Placeable, c.Status);
        AssertPosition(c, 51.46667, -0.46667);
    }

    [Fact]
    public void UnlitMastWithFeetAglHeight()
    {
        var c = NotamClassifier.Classify(Make("UNLGTD MAST 520000N 0010000W HGT 300FT AGL"));
        Assert.Equal(NotamKind.Obstacle, c.Kind);
        AssertPosition(c, 52.0, -1.0);
        AssertNear(300, c.Obstacle!.HeightFt!.Value, HeightTol);
        Assert.False(c.Obstacle.Lit);
    }

    [Fact]
    public void TowerWithMetreAglHeightIsConvertedToFeet()
    {
        var c = NotamClassifier.Classify(Make("TOWER 520000N 0010000W HGT 50M AGL"));
        Assert.Equal(NotamKind.Obstacle, c.Kind);
        AssertNear(164.04, c.Obstacle!.HeightFt!.Value, HeightTol);
    }

    [Fact]
    public void ObstacleLightsUnserviceableIsNotAnObstacle()
    {
        var c = NotamClassifier.Classify(Make("OBST LGT U/S", qcode: "QOLAS"));
        Assert.Equal(NotamKind.Other, c.Kind);
        Assert.Equal(PlaceStatus.ListOnly, c.Status);
    }

    [Fact]
    public void TreesAreNaturalObstaclesAndNotDrawn()
    {
        var c = NotamClassifier.Classify(Make("TREES OBST 520000N 0010000W"));
        Assert.Equal(NotamKind.Other, c.Kind);
        Assert.Equal(PlaceStatus.ListOnly, c.Status);
    }

    // Regression: real texts from the live UK feed where a navaid / tower NOTAM merely mentions a crane or tower.
    [Theory]
    [InlineData("QNVXX", "VOR/DME LON/LONDON 113.6MHZ VOR PART MAY OBSERVE BEARING FLUC WITHIN THE 155-195 DEG. MAG. SECTOR RADIALS DUE CRANE OPR")]
    [InlineData("QSTLC", "ATC TWR TOWER AND AIRFIELD MANAGEMENT FACILITIES CLSD.")]
    public void NonObstacleQcodeMentioningCraneOrTowerIsNotAnObstacle(string qcode, string message)
    {
        var c = NotamClassifier.Classify(Make(message, qcode: qcode, location: new MapCircle(51.4, -0.4, 5)));
        Assert.Equal(NotamKind.Other, c.Kind);
        Assert.Equal(PlaceStatus.ListOnly, c.Status);
        Assert.Null(c.Obstacle);
    }

    [Fact]
    public void ObstacleQcodeStillWinsWhenTextHasNoObstacleWord()
    {
        var c = NotamClassifier.Classify(Make("PILING RIG OPR 520000N 0010000W HGT 40FT AGL", qcode: "QOBCE"));
        Assert.Equal(NotamKind.Obstacle, c.Kind);
        Assert.Equal(PlaceStatus.Placeable, c.Status);
    }

    [Fact]
    public void TurningLoopClosureIsNotARunwayClosure()
    {
        var c = NotamClassifier.Classify(Make("TURNING LOOP RWY 08 CLSD, TWY ALPHA REMAINS AVBL", qcode: "QMXLC"));
        Assert.Equal(NotamKind.Other, c.Kind);
        Assert.Null(c.RunwayId);
    }

    [Fact]
    public void EmptyMessageAndAffectedIsOtherWithoutException()
    {
        var c = NotamClassifier.Classify(Make());
        Assert.Equal(NotamKind.Other, c.Kind);
        Assert.Equal(PlaceStatus.ListOnly, c.Status);
        Assert.Equal("Not a type that can be drawn", c.Reason);
    }
}
