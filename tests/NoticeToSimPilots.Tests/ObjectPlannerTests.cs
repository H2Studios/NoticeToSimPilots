// Tests for the ObjectPlanner component.
using NoticeToSimPilots.Core.Config;
using NoticeToSimPilots.Core.Geo;
using NoticeToSimPilots.Core.Models;
using NoticeToSimPilots.Core.Planning;

namespace NoticeToSimPilots.Tests;

public sealed class ObjectPlannerTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 26, 12, 0, 0, TimeSpan.Zero);
    private static readonly AircraftPosition Aircraft = new(51.0, 0.0, 0);
    private const string Icao = "EGXX";

    // Centre about 1.9 nm east of the aircraft, heading 90, 3000 m long.
    private static Runway MainRunway() => new("09R/27L", 51.0, 0.05, 90, 3000, 45);

    private static IReadOnlyDictionary<string, Airport> Airports(params Runway[] runways) =>
        new Dictionary<string, Airport> { [Icao] = new Airport(Icao, 51.0, 0.0, runways) };

    private static Notam MakeNotam(string id, DateTimeOffset? ends = null, DateTimeOffset? starts = null, string icao = Icao) =>
        new(id, id, icao, "", null, starts ?? Now.AddDays(-1), ends, ends is null, false, null,
            Array.Empty<AffectedElement>(), null);

    private static ClassifiedNotam Obstacle(string id, double nm, DateTimeOffset? ends = null)
    {
        var p = GeoMath.Destination(Aircraft.Lat, Aircraft.Lon, 90, nm * 1852);
        return new ClassifiedNotam(MakeNotam(id, ends), NotamKind.Obstacle, null,
            new ObstacleInfo(p.Lat, p.Lon, 100, true), PlaceStatus.Placeable, "");
    }

    private static ClassifiedNotam RunwayClosure(string id, string runwayId, DateTimeOffset? ends = null, string icao = Icao) =>
        new(MakeNotam(id, ends, icao: icao), NotamKind.RunwayClosed, runwayId, null, PlaceStatus.Placeable, "");

    private static AppConfig Config(int max = 50) => new() { MaxObjects = max };

    private static PlanResult Plan(IReadOnlyList<ClassifiedNotam> notams, AppConfig? config = null, Runway? runway = null) =>
        ObjectPlanner.Plan(Aircraft, notams, Airports(runway ?? MainRunway()), config ?? Config(), Now);

    [Fact]
    public void ObstacleInsideRadius_GivesOnePlacementWithConfiguredTitle()
    {
        var result = Plan([Obstacle("a", 3)]);

        var p = Assert.Single(result.Placements);
        Assert.Equal("a:obstacle", p.Key);
        Assert.Equal("Construction_BigCrane01", p.Title);
        Assert.Equal("a", p.NotamId);
        Assert.Equal(0, p.HeadingDeg);
        Assert.Equal(PlaceStatus.Placeable, result.Updated[0].Status);
    }

    [Fact]
    public void ObstacleOutsideRadius_IsOutOfRange()
    {
        var result = Plan([Obstacle("a", 20)]);

        Assert.Empty(result.Placements);
        Assert.Equal(PlaceStatus.OutOfRange, result.Updated[0].Status);
        Assert.Equal("Beyond 10 nm of the aircraft", result.Updated[0].Reason);
    }

    [Fact]
    public void RunwayClosure_GivesOnePlacementPerEnd_WithHeadings()
    {
        var result = Plan([RunwayClosure("r", "09R/27L")]);

        Assert.Equal(2, result.Placements.Count);
        var primary = result.Placements[0];
        var secondary = result.Placements[1];
        Assert.Equal("r:primary", primary.Key);
        Assert.Equal("r:secondary", secondary.Key);
        Assert.Equal(90, primary.HeadingDeg, 6);
        Assert.Equal(270, secondary.HeadingDeg, 6);
        Assert.Equal("NTSP_ClosureCross", primary.Title);
        Assert.Equal(PlaceStatus.Placeable, result.Updated[0].Status);
    }

    [Fact]
    public void RunwayClosure_SingleDesignatorMatchesSameRunway()
    {
        var full = Plan([RunwayClosure("r", "09R/27L")]);
        var single = Plan([RunwayClosure("r", "27L")]);

        Assert.Equal(full.Placements, single.Placements);
    }

    [Theory]
    [InlineData("09")]
    [InlineData("27")]
    public void RunwayClosure_NumberOnlyMatchesByNumber(string runwayId)
    {
        var result = Plan([RunwayClosure("r", runwayId)]);

        Assert.Equal(2, result.Placements.Count);
        Assert.Equal(PlaceStatus.Placeable, result.Updated[0].Status);
    }

    [Fact]
    public void RunwayClosure_UnknownAirport_IsNoAirportData()
    {
        var result = Plan([RunwayClosure("r", "09R/27L", icao: "EGYY")]);

        Assert.Empty(result.Placements);
        Assert.Equal(PlaceStatus.NoAirportData, result.Updated[0].Status);
        Assert.Equal("No airport data for EGYY", result.Updated[0].Reason);
    }

    [Fact]
    public void RunwayClosure_RunwayNotFound_IsNoAirportData()
    {
        var result = Plan([RunwayClosure("r", "18")]);

        Assert.Empty(result.Placements);
        Assert.Equal(PlaceStatus.NoAirportData, result.Updated[0].Status);
        Assert.Equal("Runway 18 not found at EGXX", result.Updated[0].Reason);
    }

    [Fact]
    public void ExpiredNotam_IsExpiredAndNotPlaced()
    {
        var ended = new ClassifiedNotam(MakeNotam("a", ends: Now.AddHours(-1)), NotamKind.Obstacle, null,
            new ObstacleInfo(51.0, 0.0, 100, true), PlaceStatus.Placeable, "");

        var result = Plan([ended]);

        Assert.Empty(result.Placements);
        Assert.Equal(PlaceStatus.Expired, result.Updated[0].Status);
        Assert.Equal("Expired 2026-11-26 11:00Z", result.Updated[0].Reason);
    }

    [Fact]
    public void NotYetStartedNotam_IsExpiredWithNotActiveReason()
    {
        var future = new ClassifiedNotam(MakeNotam("a", starts: Now.AddHours(1)), NotamKind.Obstacle, null,
            new ObstacleInfo(51.0, 0.0, 100, true), PlaceStatus.Placeable, "");

        var result = Plan([future]);

        Assert.Empty(result.Placements);
        Assert.Equal(PlaceStatus.Expired, result.Updated[0].Status);
        Assert.Equal("Not active yet (starts 2026-11-26 13:00Z)", result.Updated[0].Reason);
    }

    [Fact]
    public void PermanentNotam_WithNullEndsAt_StaysActive()
    {
        var result = Plan([Obstacle("a", 2)]);

        Assert.Single(result.Placements);
    }

    [Fact]
    public void Cap_NearestFitWhole_FarthestBecomesOutOfRange()
    {
        // Runway is about 1.9 nm away (2 placements); obstacles at 3 nm and 5 nm. Input order is shuffled on purpose.
        var input = new[] { Obstacle("far", 5), RunwayClosure("run", "09R/27L"), Obstacle("near", 3) };

        var result = Plan(input, Config(max: 3));

        Assert.Equal(["run:primary", "run:secondary", "near:obstacle"], result.Placements.Select(p => p.Key));
        Assert.Equal(PlaceStatus.OutOfRange, result.Updated[0].Status);
        Assert.Equal("Over the limit of 3 objects; nearer NOTAMs are drawn first", result.Updated[0].Reason);
        Assert.Equal(PlaceStatus.Placeable, result.Updated[1].Status);
        Assert.Equal(PlaceStatus.Placeable, result.Updated[2].Status);
    }

    [Fact]
    public void Cap_RunwayClosureNeedingTwoSlots_WithOneLeft_IsNotSplit()
    {
        // Obstacle takes 1 slot; the runway needs 2 but only 1 is left, so it is not split.
        var input = new[] { RunwayClosure("run", "09R/27L"), Obstacle("near", 1) };

        var result = Plan(input, Config(max: 2));

        Assert.Equal(["near:obstacle"], result.Placements.Select(p => p.Key));
        Assert.Equal(PlaceStatus.OutOfRange, result.Updated[0].Status);
    }

    [Fact]
    public void ObstacleWithMissingTitle_IsListOnly()
    {
        var config = Config();
        config.ObjectTitles.Remove("Crane");

        var result = Plan([Obstacle("a", 2)], config);

        Assert.Empty(result.Placements);
        Assert.Equal(PlaceStatus.ListOnly, result.Updated[0].Status);
        Assert.Equal("No object title configured for Crane", result.Updated[0].Reason);
    }

    [Fact]
    public void RunwayWithBlankTitle_IsListOnly()
    {
        var config = Config();
        config.ObjectTitles["RunwayClosed"] = "  ";

        var result = Plan([RunwayClosure("r", "09R/27L")], config);

        Assert.Empty(result.Placements);
        Assert.Equal(PlaceStatus.ListOnly, result.Updated[0].Status);
        Assert.Equal("No object title configured for RunwayClosed", result.Updated[0].Reason);
    }

    [Fact]
    public void NonPlaceableKinds_PassThroughUnchanged()
    {
        var taxiway = new ClassifiedNotam(MakeNotam("t"), NotamKind.TaxiwayClosed, null, null, PlaceStatus.Placeable, "x");
        var other = new ClassifiedNotam(MakeNotam("o"), NotamKind.Other, null, null, PlaceStatus.Placeable, "y");
        var noPosition = new ClassifiedNotam(MakeNotam("n"), NotamKind.Obstacle, null,
            new ObstacleInfo(51.0, 0.0, 100, true), PlaceStatus.NoPosition, "no fix");
        var input = new[] { taxiway, other, noPosition };

        var result = Plan(input);

        Assert.Empty(result.Placements);
        Assert.Equal(input, result.Updated);
    }

    [Fact]
    public void SameInput_GivesSameOutput()
    {
        var input = new[] { Obstacle("far", 5), RunwayClosure("run", "09R/27L"), Obstacle("near", 3), Obstacle("tie", 3) };

        var first = Plan(input, Config(max: 4));
        var second = Plan(input, Config(max: 4));

        Assert.Equal(first.Placements, second.Placements);
        Assert.Equal(first.Updated, second.Updated);
    }

    [Fact]
    public void Updated_HasSameLengthAndOrderAsInput()
    {
        var input = new[] { Obstacle("c", 2), Obstacle("a", 30), RunwayClosure("b", "09R/27L") };

        var result = Plan(input);

        Assert.Equal(input.Length, result.Updated.Count);
        for (int i = 0; i < input.Length; i++)
            Assert.Equal(input[i].Notam.Id, result.Updated[i].Notam.Id);
    }
}
