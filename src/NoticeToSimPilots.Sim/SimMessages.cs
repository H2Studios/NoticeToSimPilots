// Byte-level parsers for SimConnect messages. Pure functions, no native calls, so they are unit-tested with hand-built arrays.
// Offsets are little-endian. Header: dwSize @0, dwVersion @4, dwID @8.
// Where the 2024 docs page and the older C header disagree, the parsers decode both (see the comment on each one).
using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using NoticeToSimPilots.Core;
using NoticeToSimPilots.Core.Models;

namespace NoticeToSimPilots.Sim;

public sealed record AirportEntry(string Icao, double Lat, double Lon);

/// <summary>One packet of SIMCONNECT_RECV_AIRPORT_LIST. EntryNumber is the packet index, OutOf the packet count.</summary>
public sealed record AirportListPacket(uint RequestId, uint EntryNumber, uint OutOf, IReadOnlyList<AirportEntry> Airports)
{
    public bool IsLast => (ulong)EntryNumber + 1 >= OutOf;
}

public sealed record FacilityHeader(uint UserRequestId, uint UniqueRequestId, uint ParentUniqueRequestId, uint Type, bool IsListItem, uint ItemIndex, uint ListSize);

public sealed record AirportFacility(double Lat, double Lon, int RunwayCount);

public static class SimMessages
{
    public const uint RecvException = 1;
    public const uint RecvOpen = 2;
    public const uint RecvQuit = 3;
    public const uint RecvEvent = 4;
    public const uint RecvEventObjectAddRemove = 5;
    public const uint RecvSimObjectData = 8;
    public const uint RecvAssignedObjectId = 12;
    public const uint RecvAirportList = 18;

    public const uint FacilityTypeAirport = 0;
    public const uint FacilityTypeRunway = 1;

    private const int AirportListHeaderSize = 28;   // header 12 bytes, requestId @12, arraySize @16, entryNumber @20, outOf @24
    private const int AirportRecordMinSize = 33;    // C header: char Icao[9] + 3 doubles. Docs: Ident[9] + Region[3] + 3 doubles (36; 40 if aligned)
    private const int AirportRecordMaxSize = 64;
    private const int FacilityDataEndSize = 16;
    private const int FacilityDataMinSize = 48;     // 28-byte header with DWORD fields + the smallest payload (airport, 20 bytes)
    private const int AirportPayloadLength = 20;    // lat f64, lon f64, nRunways i32
    private const int RunwayPayloadLength = 44;     // lat f64, lon f64, heading/length/width f32, four i32 runway ends
    private const int MinPayloadOffset = 28;
    private const int MaxPayloadOffset = 44;

    // SIMCONNECT_EXCEPTION, index = value. Same order as the Python reference, checked against the docs enum.
    private static readonly string[] ExceptionNames = (
        "NONE ERROR SIZE_MISMATCH UNRECOGNIZED_ID UNOPENED VERSION_MISMATCH TOO_MANY_GROUPS NAME_UNRECOGNIZED " +
        "TOO_MANY_EVENT_NAMES EVENT_ID_DUPLICATE TOO_MANY_MAPS TOO_MANY_OBJECTS TOO_MANY_REQUESTS WEATHER_INVALID_PORT " +
        "WEATHER_INVALID_METAR WEATHER_UNABLE_TO_GET_OBSERVATION WEATHER_UNABLE_TO_CREATE_STATION WEATHER_UNABLE_TO_REMOVE_STATION " +
        "INVALID_DATA_TYPE INVALID_DATA_SIZE DATA_ERROR INVALID_ARRAY CREATE_OBJECT_FAILED LOAD_FLIGHTPLAN_FAILED " +
        "OPERATION_INVALID_FOR_OBJECT_TYPE ILLEGAL_OPERATION ALREADY_SUBSCRIBED INVALID_ENUM DEFINITION_ERROR DUPLICATE_ID DATUM_ID " +
        "OUT_OF_BOUNDS ALREADY_CREATED OBJECT_OUTSIDE_REALITY_BUBBLE OBJECT_CONTAINER OBJECT_AI OBJECT_ATC OBJECT_SCHEDULE " +
        "JETWAY_DATA ACTION_NOT_FOUND NOT_AN_ACTION INCORRECT_ACTION_PARAMS GET_INPUT_EVENT_FAILED SET_INPUT_EVENT_FAILED " +
        "EVENT_NAME_RESERVED INTERNAL CAMERA_API").Split(' ', StringSplitOptions.RemoveEmptyEntries);

    private static readonly string[] CompassNames = { "N", "NE", "E", "SE", "S", "SW", "W", "NW" };

    private static int _unparsableWarned;

    public static uint RecvId(ReadOnlySpan<byte> m)
    {
        Require(m, 12, "header");
        return U32(m, 8);
    }

    public static string ExceptionName(uint code) =>
        code < ExceptionNames.Length ? ExceptionNames[code] : code.ToString(CultureInfo.InvariantCulture);

    /// <summary>Returns (exception code, send id) from SIMCONNECT_RECV_EXCEPTION.</summary>
    public static (uint Code, uint SendId) ParseException(ReadOnlySpan<byte> m)
    {
        Require(m, 20, "exception");
        return (U32(m, 12), U32(m, 16));
    }

    /// <summary>Returns (request id, object id) from SIMCONNECT_RECV_ASSIGNED_OBJECT_ID.</summary>
    public static (uint RequestId, uint ObjectId) ParseAssignedObjectId(ReadOnlySpan<byte> m)
    {
        Require(m, 20, "assigned object id");
        return (U32(m, 12), U32(m, 16));
    }

    public static uint SimObjectDataRequestId(ReadOnlySpan<byte> m)
    {
        Require(m, 16, "simobject data");
        return U32(m, 12);
    }

    /// <summary>
    /// Returns (lat, lon, heading true) from SIMOBJECT_DATA. The three doubles are the last 24 bytes of the message,
    /// so this holds for the normal 64-byte message (payload at 40) and for longer ones.
    /// </summary>
    public static (double Lat, double Lon, double HeadingTrue) ParsePosition(ReadOnlySpan<byte> m)
    {
        Require(m, 40, "simobject data");
        int end = m.Length;
        return (F64(m, end - 24), F64(m, end - 16), F64(m, end - 8));
    }

    /// <summary>Returns (event id, object id) from SIMCONNECT_RECV_EVENT_OBJECT_ADDREMOVE. Object id is dwData.</summary>
    public static (uint EventId, uint ObjectId) ParseObjectAddRemove(ReadOnlySpan<byte> m)
    {
        Require(m, 24, "object add/remove");
        return (U32(m, 16), U32(m, 20));
    }

    /// <summary>
    /// Decodes one SIMCONNECT_RECV_AIRPORT_LIST packet. The record size comes from the data (see AirportRecordSize), which covers
    /// the 33-byte C header layout, the 36-byte packed docs layout and the 40-byte aligned one. Returns null when it cannot be decoded.
    /// </summary>
    public static AirportListPacket? ParseAirportList(ReadOnlySpan<byte> m)
    {
        if (m.Length < AirportListHeaderSize) return Unparsable<AirportListPacket>("airport list", m);
        uint requestId = U32(m, 12), arraySize = U32(m, 16), entry = U32(m, 20), outOf = U32(m, 24);
        int body = m.Length - AirportListHeaderSize;
        if (body == 0) return new AirportListPacket(requestId, entry, outOf, Array.Empty<AirportEntry>());
        if (AirportRecordSize(m, body, arraySize) is not int recordSize) return Unparsable<AirportListPacket>("airport list", m);

        int count = body / recordSize;
        var airports = new List<AirportEntry>(count);
        for (int i = 0; i < count; i++)
        {
            int o = AirportListHeaderSize + i * recordSize;
            airports.Add(new AirportEntry(
                ReadFixedString(m.Slice(o, 9)),
                F64(m, o + recordSize - 24),
                F64(m, o + recordSize - 16)));
        }
        return new AirportListPacket(requestId, entry, outOf, airports);
    }

    // shortcut: on MSFS 2024 a real 41068-byte packet was rejected by "record size = body / dwArraySize" (dwArraySize was not logged).
    // So try that size first, then every size 33..64 that divides the body, and take the first where every record looks like an airport.
    // Replace with the fixed size once the layout is confirmed on the x64 PC (the failure log now includes the packet's first bytes).
    private static int? AirportRecordSize(ReadOnlySpan<byte> m, int body, uint arraySize)
    {
        int fromArraySize = arraySize > 0 && arraySize <= (uint)body && body % (int)arraySize == 0 ? body / (int)arraySize : 0;
        foreach (int size in Enumerable.Range(AirportRecordMinSize, AirportRecordMaxSize - AirportRecordMinSize + 1).Prepend(fromArraySize))
        {
            if (size >= AirportRecordMinSize && body % size == 0 && AllLookLikeAirports(m, size)) return size;
        }
        return null;
    }

    /// <summary>True when every record has a printable non-empty ident and a latitude and longitude in range (the doubles are the last 24 bytes).</summary>
    private static bool AllLookLikeAirports(ReadOnlySpan<byte> m, int recordSize)
    {
        for (int o = AirportListHeaderSize; o + recordSize <= m.Length; o += recordSize)
        {
            ReadOnlySpan<byte> ident = m.Slice(o, 9);
            int length = ident.IndexOf((byte)0);
            if (length < 0) length = ident.Length;
            if (length == 0) return false;
            foreach (byte b in ident[..length])
                if (b <= 0x20 || b > 0x7E) return false;

            double lat = F64(m, o + recordSize - 24), lon = F64(m, o + recordSize - 16);
            if (!(lat is >= -90.0 and <= 90.0 && lon is >= -180.0 and <= 180.0)) return false;
        }
        return true;
    }

    // shortcut: doc page says FACILITY_DATA / FACILITY_DATA_END are 29 / 30, the C header says 28 / 29. Both are accepted
    // and the message is identified by shape. Hard-code the right ids once confirmed on the x64 PC (SimConnect.dll + MSFS 2024).
    private static bool HasFacilityRecvId(ReadOnlySpan<byte> m)
    {
        uint id = U32(m, 8);
        return id is 28 or 29 or 30;
    }

    /// <summary>FACILITY_DATA_END for our request: dwSize 16 and UserRequestId @12 matches.</summary>
    public static bool IsFacilityDataEnd(ReadOnlySpan<byte> m, uint requestId) =>
        m.Length >= FacilityDataEndSize && HasFacilityRecvId(m)
        && U32(m, 0) == FacilityDataEndSize && U32(m, 12) == requestId;

    /// <summary>FACILITY_DATA for our request: dwSize at least 48, UserRequestId @12 matches, Type @24 is airport or runway.</summary>
    public static bool IsFacilityData(ReadOnlySpan<byte> m, uint requestId) =>
        m.Length >= FacilityDataMinSize && HasFacilityRecvId(m)
        && U32(m, 0) >= FacilityDataMinSize && U32(m, 12) == requestId
        && (U32(m, 24) == FacilityTypeAirport || U32(m, 24) == FacilityTypeRunway);

    /// <summary>Type field of a FACILITY_DATA message. It is a DWORD at 24 in both header layouts.</summary>
    public static uint FacilityType(ReadOnlySpan<byte> m)
    {
        Require(m, 28, "facility type");
        return U32(m, 24);
    }

    /// <summary>
    /// Payload start, derived from the message length: the payload is the last payloadLength bytes.
    /// Accepted only when it lies in 28..44 (bool layout puts it at 37, DWORD layout at 40). Otherwise null.
    /// </summary>
    public static int? FacilityPayloadOffset(int messageLength, int payloadLength)
    {
        int offset = messageLength - payloadLength;
        return offset is >= MinPayloadOffset and <= MaxPayloadOffset ? offset : null;
    }

    /// <summary>
    /// Header fields for a FACILITY_DATA message whose payload starts at payloadOffset. IsListItem is one byte at 28 in the
    /// bool layout and a DWORD in the DWORD layout (its low byte is the same), so it is read as a byte.
    /// ItemIndex and ListSize sit just before the payload in both layouts.
    /// </summary>
    public static FacilityHeader ParseFacilityHeader(ReadOnlySpan<byte> m, int payloadOffset)
    {
        Require(m, payloadOffset, "facility header");
        return new FacilityHeader(U32(m, 12), U32(m, 16), U32(m, 20), U32(m, 24),
            m[28] != 0, U32(m, payloadOffset - 8), U32(m, payloadOffset - 4));
    }

    /// <summary>Airport payload (20 bytes, last in the message): lat f64, lon f64, nRunways i32. Null if undecodable.</summary>
    public static AirportFacility? ParseAirportFacility(ReadOnlySpan<byte> m)
    {
        if (FacilityPayloadOffset(m.Length, AirportPayloadLength) is not int o)
            return Unparsable<AirportFacility>("airport facility", m);
        return new AirportFacility(F64(m, o), F64(m, o + 8), I32(m, o + 16));
    }

    /// <summary>Runway payload (44 bytes, last in the message), mapped to Core's Runway. Null if undecodable.</summary>
    public static Runway? ParseRunway(ReadOnlySpan<byte> m)
    {
        if (FacilityPayloadOffset(m.Length, RunwayPayloadLength) is not int o)
            return Unparsable<Runway>("runway facility", m);
        string designator = RunwayDesignator(I32(m, o + 28), I32(m, o + 32), I32(m, o + 36), I32(m, o + 40));
        return new Runway(designator, F64(m, o), F64(m, o + 8), F32(m, o + 16), F32(m, o + 20), F32(m, o + 24));
    }

    /// <summary>Builds "09L/27R" from primary and secondary number and designator. Secondary 0 gives a single end.</summary>
    public static string RunwayDesignator(int primaryNumber, int primaryDesignator, int secondaryNumber, int secondaryDesignator)
    {
        string primary = EndName(primaryNumber, primaryDesignator);
        string secondary = EndName(secondaryNumber, secondaryDesignator);
        return string.Join("/", new[] { primary, secondary }.Where(s => s.Length > 0));
    }

    private static string EndName(int number, int designator)
    {
        if (number is >= 1 and <= 36) return number.ToString("00", CultureInfo.InvariantCulture) + DesignatorLetter(designator);
        if (number is >= 37 and <= 44) return CompassNames[number - 37];
        return string.Empty;
    }

    // Docs: 0 none, 1 LEFT, 2 RIGHT, 3 CENTER, 4 WATER (letter W, as in the brief), 5 A, 6 B.
    private static string DesignatorLetter(int designator) => designator switch
    {
        1 => "L",
        2 => "R",
        3 => "C",
        4 => "W",
        5 => "A",
        6 => "B",
        _ => string.Empty,
    };

    private static string ReadFixedString(ReadOnlySpan<byte> span)
    {
        int end = span.IndexOf((byte)0);
        return Encoding.ASCII.GetString(end < 0 ? span : span[..end]);
    }

    /// <summary>Logs the first undecodable message only. Returns null so callers can return it directly.</summary>
    private static T? Unparsable<T>(string what, ReadOnlySpan<byte> m) where T : class
    {
        if (Interlocked.Exchange(ref _unparsableWarned, 1) == 0)
        {
            uint dwSize = m.Length >= 4 ? U32(m, 0) : 0;
            Log.Warn($"{what}: cannot decode a message with dwSize {dwSize} ({m.Length} bytes); ignoring it. Later ones are not logged. " +
                     $"First bytes: {Convert.ToHexString(m[..Math.Min(m.Length, 96)])}");
        }
        return null;
    }

    private static void Require(ReadOnlySpan<byte> m, int length, string what)
    {
        if (m.Length < length)
            throw new InvalidDataException($"{what}: message is {m.Length} bytes, needs at least {length}.");
    }

    private static uint U32(ReadOnlySpan<byte> m, int off) => BinaryPrimitives.ReadUInt32LittleEndian(m[off..]);
    private static int I32(ReadOnlySpan<byte> m, int off) => BinaryPrimitives.ReadInt32LittleEndian(m[off..]);
    private static double F64(ReadOnlySpan<byte> m, int off) => BinaryPrimitives.ReadDoubleLittleEndian(m[off..]);
    private static float F32(ReadOnlySpan<byte> m, int off) => BinaryPrimitives.ReadSingleLittleEndian(m[off..]);
}
