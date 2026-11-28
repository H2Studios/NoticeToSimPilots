// Byte-level tests for SimMessages. Every array is built by hand with BinaryPrimitives, so the offsets are the spec.
using System.Buffers.Binary;
using System.Text;
using NoticeToSimPilots.Core.Models;
using NoticeToSimPilots.Sim;

namespace NoticeToSimPilots.Tests;

public class SimMessagesTests
{
    // ---- builders -------------------------------------------------------------------------

    /// <summary>A message of the given length with dwSize = length, dwVersion 0 and dwID = id.</summary>
    private static byte[] NewMessage(int length, uint id)
    {
        var m = new byte[length];
        PutU32(m, 0, (uint)length);
        PutU32(m, 8, id);
        return m;
    }

    private static void PutU32(byte[] m, int off, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(m.AsSpan(off), v);
    private static void PutI32(byte[] m, int off, int v) => BinaryPrimitives.WriteInt32LittleEndian(m.AsSpan(off), v);
    private static void PutF64(byte[] m, int off, double v) => BinaryPrimitives.WriteDoubleLittleEndian(m.AsSpan(off), v);
    private static void PutF32(byte[] m, int off, float v) => BinaryPrimitives.WriteSingleLittleEndian(m.AsSpan(off), v);

    /// <summary>Airport list packet: header 28 bytes, then records of recordSize bytes (33 = C header, 36 = docs).</summary>
    private static byte[] AirportListPacketBytes(int recordSize, uint requestId, uint entry, uint outOf,
        params (string Icao, double Lat, double Lon)[] records)
    {
        var m = new byte[28 + records.Length * recordSize];
        PutU32(m, 0, (uint)m.Length);
        PutU32(m, 8, SimMessages.RecvAirportList);
        PutU32(m, 12, requestId);
        PutU32(m, 16, (uint)records.Length);   // arraySize
        PutU32(m, 20, entry);
        PutU32(m, 24, outOf);
        for (int i = 0; i < records.Length; i++)
        {
            int o = 28 + i * recordSize;
            byte[] icao = Encoding.ASCII.GetBytes(records[i].Icao);   // shorter codes stay NUL-padded
            Array.Copy(icao, 0, m, o, icao.Length);
            if (recordSize == 36) m[o + 9] = (byte)'E';               // Region[3], only in the 36-byte layout
            PutF64(m, o + recordSize - 24, records[i].Lat);
            PutF64(m, o + recordSize - 16, records[i].Lon);
            PutF64(m, o + recordSize - 8, 0);                         // altitude
        }
        return m;
    }

    /// <summary>
    /// Facility data message. payloadOffset is 37 for the bool IsListItem layout and 40 for the DWORD layout.
    /// Header fields: UserRequestId @12, Type @24, IsListItem @28, ItemIndex @payload-8, ListSize @payload-4.
    /// </summary>
    private static byte[] FacilityMessage(int payloadOffset, uint requestId, uint type, int payloadLength, uint id = 29)
    {
        var m = NewMessage(payloadOffset + payloadLength, id);
        PutU32(m, 12, requestId);
        PutU32(m, 24, type);
        if (payloadOffset == 37)
        {
            m[28] = 1;                 // bool IsListItem
            PutU32(m, 29, 3);          // ItemIndex
            PutU32(m, 33, 7);          // ListSize
        }
        else
        {
            PutU32(m, 28, 1);          // DWORD IsListItem
            PutU32(m, 32, 3);
            PutU32(m, 36, 7);
        }
        return m;
    }

    private static byte[] AirportPayloadMessage(int payloadOffset, uint requestId) =>
        WithAirportPayload(FacilityMessage(payloadOffset, requestId, SimMessages.FacilityTypeAirport, 20), payloadOffset);

    private static byte[] WithAirportPayload(byte[] m, int payloadOffset)
    {
        PutF64(m, payloadOffset, 51.4775);
        PutF64(m, payloadOffset + 8, -0.4614);
        PutI32(m, payloadOffset + 16, 4);
        return m;
    }

    private static byte[] RunwayPayloadMessage(int payloadOffset, uint requestId, int primaryNumber, int primaryDesignator,
        int secondaryNumber, int secondaryDesignator)
    {
        var m = FacilityMessage(payloadOffset, requestId, SimMessages.FacilityTypeRunway, 44);
        int p = payloadOffset;
        PutF64(m, p, 51.4700);
        PutF64(m, p + 8, -0.4543);
        PutF32(m, p + 16, 90.0f);     // heading
        PutF32(m, p + 20, 3900.0f);   // length
        PutF32(m, p + 24, 45.0f);     // width
        PutI32(m, p + 28, primaryNumber);
        PutI32(m, p + 32, primaryDesignator);
        PutI32(m, p + 36, secondaryNumber);
        PutI32(m, p + 40, secondaryDesignator);
        return m;
    }

    // ---- exception ------------------------------------------------------------------------

    [Fact]
    public void ParseException_ReadsCodeAndSendId()
    {
        var m = NewMessage(20, SimMessages.RecvException);
        PutU32(m, 12, 20);
        PutU32(m, 16, 777);

        var (code, sendId) = SimMessages.ParseException(m);

        Assert.Equal(20u, code);
        Assert.Equal(777u, sendId);
    }

    [Theory]
    [InlineData(20u, "DATA_ERROR")]
    [InlineData(1u, "ERROR")]
    [InlineData(0u, "NONE")]
    [InlineData(999u, "999")]
    public void ExceptionName_MapsKnownCodesAndFallsBackToNumber(uint code, string expected)
    {
        Assert.Equal(expected, SimMessages.ExceptionName(code));
    }

    // ---- assigned object id, add/remove, position -------------------------------------------

    [Fact]
    public void ParseAssignedObjectId_ReadsRequestIdAndObjectId()
    {
        var m = NewMessage(20, SimMessages.RecvAssignedObjectId);
        PutU32(m, 12, 55);
        PutU32(m, 16, 4242);

        var (requestId, objectId) = SimMessages.ParseAssignedObjectId(m);

        Assert.Equal(55u, requestId);
        Assert.Equal(4242u, objectId);
    }

    [Fact]
    public void ParseObjectAddRemove_ReadsEventIdAndObjectId()
    {
        var m = NewMessage(24, SimMessages.RecvEventObjectAddRemove);
        PutU32(m, 16, 1);      // ObjectRemoved event id
        PutU32(m, 20, 4242);   // dwData = object id

        var (eventId, objectId) = SimMessages.ParseObjectAddRemove(m);

        Assert.Equal(1u, eventId);
        Assert.Equal(4242u, objectId);
    }

    [Fact]
    public void ParsePosition_ReadsThreeDoublesFromTheEndOf64ByteMessage()
    {
        var m = NewMessage(64, SimMessages.RecvSimObjectData);
        PutU32(m, 12, 9);
        PutF64(m, 40, 1.5);
        PutF64(m, 48, -2.25);
        PutF64(m, 56, 270.0);

        var (lat, lon, heading) = SimMessages.ParsePosition(m);

        Assert.Equal(1.5, lat);
        Assert.Equal(-2.25, lon);
        Assert.Equal(270.0, heading);
    }

    [Fact]
    public void ParsePosition_ReadsFromTheEndOfALongerMessage()
    {
        // 80 bytes: the three doubles are the last 24 bytes (56..80). Bytes 40..56 hold something else and must be ignored.
        var m = NewMessage(80, SimMessages.RecvSimObjectData);
        PutF64(m, 40, 999.0);
        PutF64(m, 48, 999.0);
        PutF64(m, 56, 10.0);
        PutF64(m, 64, 20.0);
        PutF64(m, 72, 30.0);

        var (lat, lon, heading) = SimMessages.ParsePosition(m);

        Assert.Equal(10.0, lat);
        Assert.Equal(20.0, lon);
        Assert.Equal(30.0, heading);
    }

    // ---- airport list -----------------------------------------------------------------------

    [Theory]
    [InlineData(33)]
    [InlineData(36)]
    public void ParseAirportList_DecodesRecordsForEitherRecordSize(int recordSize)
    {
        byte[] m = AirportListPacketBytes(recordSize, 42, 0, 2,
            ("EGLL", 51.4775, -0.4614),
            ("KSEA", 47.4502, -122.3088));

        AirportListPacket? packet = SimMessages.ParseAirportList(m);

        Assert.NotNull(packet);
        Assert.Equal(42u, packet!.RequestId);
        Assert.Equal(0u, packet.EntryNumber);
        Assert.Equal(2u, packet.OutOf);
        Assert.Equal(2, packet.Airports.Count);
        Assert.Equal(new AirportEntry("EGLL", 51.4775, -0.4614), packet.Airports[0]);
        Assert.Equal(new AirportEntry("KSEA", 47.4502, -122.3088), packet.Airports[1]);
    }

    // The real MSFS 2024 packet was 41068 bytes (28 + 41040), and 41040 divides by both 36 and 40, so the record check must tell them apart.
    [Theory]
    [InlineData(36, 1140)]
    [InlineData(40, 1026)]
    public void ParseAirportList_FindsRecordSizeWhenArraySizeDoesNotDivideTheBody(int recordSize, int count)
    {
        var records = Enumerable.Range(0, count).Select(i => ($"E{i:D4}", 40.0 + i * 0.001, -1.0 - i * 0.001)).ToArray();
        byte[] m = AirportListPacketBytes(recordSize, 42, 0, 35, records);
        PutU32(m, 16, 37000);   // dwArraySize that does not divide the body
        Assert.Equal(41068, m.Length);

        AirportListPacket? packet = SimMessages.ParseAirportList(m);

        Assert.NotNull(packet);
        Assert.Equal(count, packet!.Airports.Count);
        Assert.Equal(new AirportEntry(records[0].Item1, records[0].Item2, records[0].Item3), packet.Airports[0]);
        Assert.Equal(new AirportEntry(records[^1].Item1, records[^1].Item2, records[^1].Item3), packet.Airports[^1]);
    }

    [Theory]
    [InlineData(0u, 1u, true)]
    [InlineData(0u, 2u, false)]
    [InlineData(1u, 2u, true)]
    public void AirportListPacket_IsLastWhenEntryPlusOneReachesOutOf(uint entry, uint outOf, bool expected)
    {
        var packet = new AirportListPacket(1, entry, outOf, Array.Empty<AirportEntry>());

        Assert.Equal(expected, packet.IsLast);
    }

    [Fact]
    public void ParseAirportList_ReturnsNullWhenRecordSizeIsTooSmall()
    {
        // 2 records in 60 bytes = 30 per record, below the 33-byte minimum.
        var m = new byte[28 + 60];
        PutU32(m, 16, 2);

        Assert.Null(SimMessages.ParseAirportList(m));
    }

    // ---- facility payloads (both header layouts must decode the same) -----------------------

    [Fact]
    public void ParseAirportFacility_IsIdenticalForBoolAndDwordLayouts()
    {
        byte[] boolLayout = AirportPayloadMessage(37, 55);
        byte[] dwordLayout = AirportPayloadMessage(40, 55);

        AirportFacility? fromBool = SimMessages.ParseAirportFacility(boolLayout);
        AirportFacility? fromDword = SimMessages.ParseAirportFacility(dwordLayout);

        Assert.NotNull(fromBool);
        Assert.Equal(fromBool, fromDword);
        Assert.Equal(new AirportFacility(51.4775, -0.4614, 4), fromBool);
    }

    [Fact]
    public void ParseRunway_IsIdenticalForBoolAndDwordLayouts()
    {
        byte[] boolLayout = RunwayPayloadMessage(37, 55, 9, 1, 27, 2);
        byte[] dwordLayout = RunwayPayloadMessage(40, 55, 9, 1, 27, 2);

        Runway? fromBool = SimMessages.ParseRunway(boolLayout);
        Runway? fromDword = SimMessages.ParseRunway(dwordLayout);

        Assert.NotNull(fromBool);
        Assert.Equal(fromBool, fromDword);
        Assert.Equal("09L/27R", fromBool!.Designator);
        Assert.Equal(51.4700, fromBool.CenterLat);
        Assert.Equal(-0.4543, fromBool.CenterLon);
        Assert.Equal(90.0, fromBool.HeadingTrue);
        Assert.Equal(3900.0, fromBool.LengthM);
        Assert.Equal(45.0, fromBool.WidthM);
    }

    [Fact]
    public void ParseAirportFacility_ReturnsNullWhenDerivedOffsetIsOutOfRange()
    {
        // 30 bytes: payload offset would be 10, below 28.
        Assert.Null(SimMessages.ParseAirportFacility(new byte[30]));
        // 80 bytes: payload offset would be 60, above 44.
        Assert.Null(SimMessages.ParseAirportFacility(new byte[80]));
    }

    [Fact]
    public void ParseRunway_ReturnsNullWhenDerivedOffsetIsOutOfRange()
    {
        Assert.Null(SimMessages.ParseRunway(new byte[60]));    // offset 16
        Assert.Null(SimMessages.ParseRunway(new byte[100]));   // offset 56
    }

    [Theory]
    [InlineData(57, 37)]   // bool layout, airport payload (20 bytes)
    [InlineData(60, 40)]   // DWORD layout, airport payload
    [InlineData(64, 44)]   // upper edge of the accepted range
    public void FacilityPayloadOffset_IsLengthMinusPayloadWhenInRange(int messageLength, int expectedOffset)
    {
        Assert.Equal(expectedOffset, SimMessages.FacilityPayloadOffset(messageLength, 20));
    }

    [Fact]
    public void FacilityPayloadOffset_IsNullOutsideRange()
    {
        Assert.Null(SimMessages.FacilityPayloadOffset(30, 20));    // 10
        Assert.Null(SimMessages.FacilityPayloadOffset(80, 20));    // 60
    }

    [Theory]
    [InlineData(37)]
    [InlineData(40)]
    public void ParseFacilityHeader_ReadsFieldsForBothLayouts(int payloadOffset)
    {
        byte[] m = FacilityMessage(payloadOffset, 55, SimMessages.FacilityTypeRunway, 44);

        FacilityHeader header = SimMessages.ParseFacilityHeader(m, payloadOffset);

        Assert.Equal(55u, header.UserRequestId);
        Assert.Equal(SimMessages.FacilityTypeRunway, header.Type);
        Assert.True(header.IsListItem);
        Assert.Equal(3u, header.ItemIndex);
        Assert.Equal(7u, header.ListSize);
    }

    // ---- facility message shape -------------------------------------------------------------

    [Theory]
    [InlineData(28u)]
    [InlineData(29u)]
    [InlineData(30u)]
    public void IsFacilityData_AcceptsDwIdsTwentyEightToThirty(uint id)
    {
        byte[] m = FacilityMessage(40, 55, SimMessages.FacilityTypeAirport, 20, id);

        Assert.True(SimMessages.IsFacilityData(m, 55));
    }

    [Fact]
    public void IsFacilityData_RejectsAnotherRequestId()
    {
        byte[] m = FacilityMessage(40, 55, SimMessages.FacilityTypeAirport, 20);

        Assert.False(SimMessages.IsFacilityData(m, 56));
    }

    [Fact]
    public void IsFacilityData_RejectsTypeSeven()
    {
        byte[] m = FacilityMessage(40, 55, 7, 20);

        Assert.False(SimMessages.IsFacilityData(m, 55));
    }

    [Theory]
    [InlineData(28u)]
    [InlineData(29u)]
    [InlineData(30u)]
    public void IsFacilityDataEnd_AcceptsDwIdsTwentyEightToThirty(uint id)
    {
        var m = NewMessage(16, id);
        PutU32(m, 12, 55);

        Assert.True(SimMessages.IsFacilityDataEnd(m, 55));
    }

    [Fact]
    public void IsFacilityDataEnd_RequiresDwSizeSixteenAndMatchingRequestId()
    {
        var wrongRequest = NewMessage(16, 29);
        PutU32(wrongRequest, 12, 56);
        Assert.False(SimMessages.IsFacilityDataEnd(wrongRequest, 55));

        // Same request id, but dwSize says 24 (and the array is 24 bytes long).
        var wrongSize = NewMessage(24, 29);
        PutU32(wrongSize, 12, 55);
        Assert.False(SimMessages.IsFacilityDataEnd(wrongSize, 55));
    }

    [Fact]
    public void FacilityDataEnd_IsNotMistakenForFacilityData()
    {
        var end = NewMessage(16, 29);
        PutU32(end, 12, 55);

        Assert.False(SimMessages.IsFacilityData(end, 55));
    }

    // ---- runway designators -----------------------------------------------------------------

    [Theory]
    [InlineData(9, 1, 27, 2, "09L/27R")]
    [InlineData(4, 0, 22, 0, "04/22")]
    [InlineData(1, 3, 19, 0, "01C/19")]
    [InlineData(37, 0, 1, 0, "N/01")]
    public void RunwayDesignator_BuildsBothEnds(int pn, int pd, int sn, int sd, string expected)
    {
        Assert.Equal(expected, SimMessages.RunwayDesignator(pn, pd, sn, sd));
    }
}
