// SimConnect.dll P/Invoke declarations and the InitPosition struct. Native.Configure picks the DLL and checks it early.
// Signatures and struct layouts follow docs.flightsimulator.com/msfs2024 (see the tests/phase0 Python reference).
using System.Reflection;
using System.Runtime.InteropServices;
using NoticeToSimPilots.Core.Abstractions;

namespace NoticeToSimPilots.Sim.Native;

internal static class SimConnectNative
{
    public const uint PeriodOnce = 1;
    public const uint PeriodSecond = 4;
    public const uint DatatypeFloat64 = 4;
    public const uint ObjectIdUser = 0;          // SimConnect.h value, not on a docs page we fetched
    public const uint Unused = 0xFFFFFFFF;       // SimConnect.h value, not on a docs page we fetched
    public const uint FacilityListAirport = 0;   // SIMCONNECT_FACILITY_LIST_TYPE_AIRPORT

    public const string DefaultDllPath = @"C:\MSFS 2024 SDK\SimConnect SDK\lib\SimConnect.dll";

    private const string LibraryName = "SimConnect";
    private const string ProbeExport = "SimConnect_AICreateSimulatedObject_EX1";
    private static readonly object ConfigureGate = new();
    private static IntPtr _library;
    private static bool _configured;

    /// <summary>
    /// Loads SimConnect.dll from dllPath, else the SIMCONNECT_DLL env var, else DefaultDllPath, and routes the
    /// P/Invokes below to it. Only the first successful call has an effect.
    /// </summary>
    public static void Configure(string? dllPath)
    {
        lock (ConfigureGate)
        {
            if (_configured) return;
            string path = FirstNonEmpty(dllPath, Environment.GetEnvironmentVariable("SIMCONNECT_DLL"), DefaultDllPath)!;

            if (!NativeLibrary.TryLoad(path, out IntPtr handle))
                throw new SimException(
                    $"Cannot load SimConnect.dll from '{path}'. It must be the 64-bit SimConnect.dll from the MSFS 2024 SDK " +
                    $"and this process must be x64 (current: {RuntimeInformation.ProcessArchitecture}). " +
                    "Pass the path to the constructor or set SIMCONNECT_DLL.");

            if (!NativeLibrary.TryGetExport(handle, ProbeExport, out _))
            {
                NativeLibrary.Free(handle);
                throw new SimException(
                    $"'{path}' has no {ProbeExport} export. It is probably an MSFS 2020 SimConnect.dll " +
                    "(for example the one bundled with python-SimConnect). Use the one from the MSFS 2024 SDK.");
            }

            _library = handle;
            NativeLibrary.SetDllImportResolver(typeof(SimConnectNative).Assembly, Resolve);
            _configured = true;
        }
    }

    private static IntPtr Resolve(string libraryName, Assembly assembly, DllImportSearchPath? searchPath) =>
        libraryName == LibraryName ? _library : IntPtr.Zero;

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Ansi)]
    public static extern int SimConnect_Open(out IntPtr hSimConnect, string name, IntPtr hWnd, uint userEventWin32, IntPtr hEvent, uint configIndex);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    public static extern int SimConnect_Close(IntPtr hSimConnect);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    public static extern int SimConnect_GetNextDispatch(IntPtr hSimConnect, out IntPtr ppData, out uint pcbData);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Ansi)]
    public static extern int SimConnect_AddToDataDefinition(IntPtr hSimConnect, uint defineId, string datumName, string unitsName, uint datumType, float epsilon, uint datumId);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    public static extern int SimConnect_RequestDataOnSimObject(IntPtr hSimConnect, uint requestId, uint defineId, uint objectId, uint period, uint flags, uint origin, uint interval, uint limit);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Ansi)]
    public static extern int SimConnect_SubscribeToSystemEvent(IntPtr hSimConnect, uint eventId, string systemEventName);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Ansi)]
    public static extern int SimConnect_AICreateSimulatedObject_EX1(IntPtr hSimConnect, string containerTitle, string livery, InitPosition initPos, uint requestId);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    public static extern int SimConnect_AIRemoveObject(IntPtr hSimConnect, uint objectId, uint requestId);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Ansi)]
    public static extern int SimConnect_AddToFacilityDefinition(IntPtr hSimConnect, uint defineId, string fieldName);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Ansi)]
    public static extern int SimConnect_RequestFacilityData(IntPtr hSimConnect, uint defineId, uint requestId, string icao, string region);

    // Docs page is titled simconnect_requestfaciliteslist and its C syntax spells it "Facilites". The export name is unverified here.
    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    public static extern int SimConnect_RequestFacilitiesList(IntPtr hSimConnect, uint listType, uint requestId);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    public static extern int SimConnect_GetLastSentPacketID(IntPtr hSimConnect, out uint pdwSendId);
}

/// <summary>SIMCONNECT_DATA_INITPOSITION. Altitude in feet. Pack 1, no padding.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal struct InitPosition
{
    public double Latitude;
    public double Longitude;
    public double Altitude;
    public double Pitch;
    public double Bank;
    public double Heading;
    public uint OnGround;
    public uint Airspeed;

    public InitPosition(double lat, double lon, double altFeet, double pitch, double bank, double heading, uint onGround, uint airspeed)
    {
        Latitude = lat; Longitude = lon; Altitude = altFeet; Pitch = pitch; Bank = bank; Heading = heading;
        OnGround = onGround; Airspeed = airspeed;
    }
}
