// Great-circle helpers on a spherical Earth (radius 6371008.8 m).
using System;

namespace NoticeToSimPilots.Core.Geo;

public readonly record struct GeoPoint(double Lat, double Lon);
public readonly record struct AircraftPosition(double Lat, double Lon, double HeadingTrue);

public static class GeoMath
{
    private const double EarthRadiusM = 6371008.8;
    private const double MetresPerNm = 1852.0;
    private const double Rad = Math.PI / 180.0;

    public static double DistanceNm(double lat1, double lon1, double lat2, double lon2)
    {
        double dLat = (lat2 - lat1) * Rad;
        double dLon = (lon2 - lon1) * Rad;
        double a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2)
                 + Math.Cos(lat1 * Rad) * Math.Cos(lat2 * Rad) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        double c = 2 * Math.Atan2(Math.Sqrt(Math.Min(1.0, a)), Math.Sqrt(Math.Max(0.0, 1 - a)));
        return EarthRadiusM * c / MetresPerNm;
    }

    public static double BearingDeg(double lat1, double lon1, double lat2, double lon2)
    {
        double phi1 = lat1 * Rad, phi2 = lat2 * Rad, dLon = (lon2 - lon1) * Rad;
        double y = Math.Sin(dLon) * Math.Cos(phi2);
        double x = Math.Cos(phi1) * Math.Sin(phi2) - Math.Sin(phi1) * Math.Cos(phi2) * Math.Cos(dLon);
        return ((Math.Atan2(y, x) / Rad) % 360 + 360) % 360;
    }

    public static GeoPoint Destination(double lat, double lon, double bearingDeg, double metres)
    {
        double delta = metres / EarthRadiusM;
        double theta = bearingDeg * Rad;
        double phi1 = lat * Rad, lambda1 = lon * Rad;
        double phi2 = Math.Asin(Math.Sin(phi1) * Math.Cos(delta) + Math.Cos(phi1) * Math.Sin(delta) * Math.Cos(theta));
        double lambda2 = lambda1 + Math.Atan2(Math.Sin(theta) * Math.Sin(delta) * Math.Cos(phi1),
                                              Math.Cos(delta) - Math.Sin(phi1) * Math.Sin(phi2));
        double lon2 = ((lambda2 / Rad + 540) % 360 + 360) % 360 - 180;
        return new GeoPoint(phi2 / Rad, lon2);
    }
}
