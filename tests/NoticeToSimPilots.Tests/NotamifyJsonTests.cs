// Tests for the NotamifyJson component.
using NoticeToSimPilots.Core.Providers;

namespace NoticeToSimPilots.Tests;

public sealed class NotamifyJsonTests
{
    private const string DocumentedSample = """
{"notams":[{"ends_at":"2025-03-21T15:30:00Z","icao_code":"LIMA","icao_message":"C0184/25 NOTAMN\nQ) LIMM/QFAXX/IV/NBO/A /000/999/4505N00736E005\nA) LIMA B) 2503181200 C) 2503211530\nD) 18 1200-1530, 19-21 0800-1100 1200-1530\nE) TESTO ITALIANO: REF AIP AD 2 LIMA 1-1","id":"263dbe90-b168-412f-aa9a-0555fa9cd736","interpretation":{"affected_elements":[{"details":"Announced parachuting operations are causing delays to traffic.","effect":"RESTRICTED","identifier":"Notam W0738/25 parachuting area","type":"AIRSPACE"},{"details":"All traffic subject to service delays.","effect":"RESTRICTED","identifier":"AIR TRAFFIC CONTROL","type":"SERVICE"}],"category":"OTHER","description":"All traffic is subject to delays due to military parachute drop activities.","excerpt":"Traffic delays due to military parachute activities.","map_elements":[{"area_number":null,"coordinates":[{"lat":52.224722,"lon":20.991111,"radius_nm":0.11,"raw_radius":"200M","raw_string":"521329N 0205928E"}],"description":"Laser and reflector at position.","element_type":"circle","geojson":{"geometry":{"coordinates":[[[20.991111,52.2265540978663],[20.99,52.22],[20.991111,52.2265540978663]]],"type":"Polygon"},"properties":{"element_type":"circle","radius_nm":0.11},"type":"Feature"}}],"schedules":[{"description":"On March 18 from 12:00 to 15:30.","is_sunrise_sunset":false,"rrule":"DTSTART:20250318T120000Z\nRRULE:FREQ=DAILY;UNTIL=20250318T153000Z;BYHOUR=12;BYMINUTE=0;BYSECOND=0","source":"18 1200-1530"}],"subcategory":"OTHER"},"is_estimated":false,"is_permanent":false,"issued_at":"2025-03-17T12:06:00Z","location":"LIMA","message":"TESTO ITALIANO: TUTTO IL TRAFFICO E' SOGGETTO A RITARDI","notam_number":"C0184/25","qcode":"QFAXX","starts_at":"2025-03-18T12:00:00Z"}],"page":1,"per_page":30,"total_count":45}
""";

    // One-NOTAM page wrapping the given NOTAM object JSON.
    private static string Page(string notam) =>
        $$"""{"notams":[{{notam}}],"total_count":1,"page":1,"per_page":30}""";

    [Fact]
    public void Parses_documented_sample()
    {
        var (notams, total, page, perPage) = NotamifyJson.ParsePage(DocumentedSample);

        Assert.Equal(45, total);
        Assert.Equal(1, page);
        Assert.Equal(30, perPage);
        var n = Assert.Single(notams);
        Assert.Equal("263dbe90-b168-412f-aa9a-0555fa9cd736", n.Id);
        Assert.Equal("C0184/25", n.Number);
        Assert.Equal("LIMA", n.Icao);
        Assert.Equal("QFAXX", n.Qcode);
        Assert.Equal(new DateTimeOffset(2025, 3, 18, 12, 0, 0, TimeSpan.Zero), n.StartsAt);
        Assert.Equal(new DateTimeOffset(2025, 3, 21, 15, 30, 0, TimeSpan.Zero), n.EndsAt);
        Assert.False(n.IsPermanent);
        Assert.False(n.IsEstimated);
        Assert.Equal(2, n.Affected.Count);
        Assert.Equal(("AIRSPACE", "Notam W0738/25 parachuting area", "RESTRICTED"), (n.Affected[0].Type, n.Affected[0].Identifier, n.Affected[0].Effect));
        Assert.Equal("SERVICE", n.Affected[1].Type);
        Assert.NotNull(n.Location);
        Assert.Equal(52.224722, n.Location!.Lat, 6);
        Assert.Equal(20.991111, n.Location.Lon, 6);
        Assert.Equal(0.11, n.Location.RadiusNm, 6);
        Assert.StartsWith("C0184/25 NOTAMN", n.IcaoMessage);
    }

    [Fact]
    public void Null_interpretation_and_missing_map_elements_parse()
    {
        const string json = """
{"id":"a1","notam_number":"A1/26","location":"EGLL","icao_code":null,"starts_at":"2026-01-01T00:00:00Z","ends_at":"2026-02-01T00:00:00Z","is_permanent":false,"is_estimated":true,"message":"X","icao_message":null,"qcode":null,"interpretation":null}
""";
        var n = Assert.Single(NotamifyJson.Parse(Page(json)));
        Assert.Empty(n.Affected);
        Assert.Null(n.Location);
        Assert.Null(n.IcaoMessage);
        Assert.Null(n.Qcode);
        Assert.True(n.IsEstimated);
        Assert.Equal("EGLL", n.Icao);
    }

    [Fact]
    public void Permanent_notam_has_null_end()
    {
        const string json = """
{"id":"a2","notam_number":"A2/26","location":"EGLL","icao_code":"EGLL","starts_at":"2026-01-01T00:00:00Z","ends_at":"2099-12-31T23:59:00Z","is_permanent":true,"is_estimated":false,"message":"BIRD HAZARD"}
""";
        var n = Assert.Single(NotamifyJson.Parse(Page(json)));
        Assert.True(n.IsPermanent);
        Assert.Null(n.EndsAt);
    }

    [Fact]
    public void US_three_letter_location_uses_icao_code()
    {
        const string json = """
{"id":"a3","notam_number":"A3/26","location":"CVG","icao_code":"KCVG","starts_at":"2026-01-01T00:00:00Z","ends_at":"2026-02-01T00:00:00Z","is_permanent":false,"is_estimated":false,"message":"X"}
""";
        Assert.Equal("KCVG", Assert.Single(NotamifyJson.Parse(Page(json))).Icao);
    }

    [Fact]
    public void Missing_icao_code_falls_back_to_location()
    {
        const string json = """
{"id":"a4","notam_number":"A4/26","location":"cvg","starts_at":"2026-01-01T00:00:00Z","ends_at":null,"is_permanent":false,"is_estimated":false,"message":"X"}
""";
        var n = Assert.Single(NotamifyJson.Parse(Page(json)));
        Assert.Equal("CVG", n.Icao);
        Assert.Null(n.EndsAt);
    }
}
