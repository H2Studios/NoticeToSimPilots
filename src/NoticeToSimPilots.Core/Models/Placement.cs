namespace NoticeToSimPilots.Core.Models;

// Key = "{notamId}:{part}", for example "abc:primary". Never a text prefix.
public sealed record Placement(string Key, string Title, double Lat, double Lon, double HeadingDeg, string NotamId);
