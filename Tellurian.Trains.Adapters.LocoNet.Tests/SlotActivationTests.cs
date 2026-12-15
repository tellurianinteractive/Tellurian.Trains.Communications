using Microsoft.Extensions.Logging.Abstractions;
using Tellurian.Trains.Communications.Interfaces.Locos;
using Tellurian.Trains.Protocols.LocoNet;

namespace Tellurian.Trains.Adapters.LocoNet.Tests;

[TestClass]
public class SlotActivationTests
{
    public required TestContext TestContext { get; set; }

    [TestMethod]
    public async Task DriveAsyncSendsNullMoveWhenSlotReplyIsCommon()
    {
        var channel = new MockChannel();
        var adapter = new Adapter(channel, NullLogger<Adapter>.Instance);
        await adapter.StartReceiveAsync(TestContext.CancellationToken);

        var driveTask = adapter.DriveAsync(
            Address.From(1375),
            new Drive { Direction = Direction.Forward, Speed = Speed.Set126(50) },
            TestContext.CancellationToken);

        await WaitForOpcodeAsync(channel, 0xBF, TestContext.CancellationToken);
        channel.SimulateReceive(BuildSlotReply(slot: 0x0B, address: 1375, status: SlotStatus.Common));

        await WaitForOpcodeAsync(channel, 0xBA, TestContext.CancellationToken);
        channel.SimulateReceive(BuildSlotReply(slot: 0x0B, address: 1375, status: SlotStatus.InUse));

        Assert.IsTrue(await driveTask);

        var opcodes = channel.SentData.Select(b => b[0]).ToArray();
        CollectionAssert.AreEqual(new byte[] { 0xBF, 0xBA, 0xA0, 0xA1 }, opcodes);

        var moveSlot = channel.SentData[1];
        Assert.AreEqual(0x0B, moveSlot[1]);
        Assert.AreEqual(0x0B, moveSlot[2]);
    }

    [TestMethod]
    public async Task DriveAsyncSkipsNullMoveWhenSlotReplyIsInUse()
    {
        var channel = new MockChannel();
        var adapter = new Adapter(channel, NullLogger<Adapter>.Instance);
        await adapter.StartReceiveAsync(TestContext.CancellationToken);

        var driveTask = adapter.DriveAsync(
            Address.From(1375),
            new Drive { Direction = Direction.Forward, Speed = Speed.Set126(50) },
            TestContext.CancellationToken);

        await WaitForOpcodeAsync(channel, 0xBF, TestContext.CancellationToken);
        channel.SimulateReceive(BuildSlotReply(slot: 0x0B, address: 1375, status: SlotStatus.InUse));

        Assert.IsTrue(await driveTask);

        var opcodes = channel.SentData.Select(b => b[0]).ToArray();
        CollectionAssert.AreEqual(new byte[] { 0xBF, 0xA0, 0xA1 }, opcodes);
    }

    private static byte[] BuildSlotReply(byte slot, ushort address, SlotStatus status)
    {
        var slotData = new SlotData
        {
            SlotNumber = slot,
            Address = address,
            Speed = 0,
            Direction = true,
            Status = status,
            Consist = ConsistStatus.NotInConsist,
            DecoderType = DecoderType.Steps128,
            TrackStatus = TrackStatus.PowerOn | TrackStatus.NotIdle | TrackStatus.LocoNet11,
            F0 = false, F1 = false, F2 = false, F3 = false, F4 = false,
            F5 = false, F6 = false, F7 = false, F8 = false,
            DeviceId = 0,
            Status2 = 0
        };
        var bytes = slotData.ToBytes(0xE7);
        var framed = new byte[14];
        Array.Copy(bytes, framed, 13);
        framed[13] = CalculateChecksum(framed);
        return framed;
    }

    private static byte CalculateChecksum(byte[] data)
    {
        byte check = 0;
        for (int i = 0; i < data.Length - 1; i++) check ^= data[i];
        return (byte)~check;
    }

    private static async Task WaitForOpcodeAsync(MockChannel channel, byte opcode, CancellationToken cancellationToken)
    {
        for (int i = 0; i < 200; i++)
        {
            if (channel.SentData.Any(b => b.Length > 0 && b[0] == opcode)) return;
            await Task.Delay(10, cancellationToken);
        }
        Assert.Fail($"Expected opcode 0x{opcode:X2} not sent within timeout");
    }
}
