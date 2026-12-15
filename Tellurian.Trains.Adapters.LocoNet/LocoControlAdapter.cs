using Microsoft.Extensions.Logging;
using Tellurian.Trains.Communications.Interfaces.Locos;
using Tellurian.Trains.Protocols.LocoNet;
using Tellurian.Trains.Protocols.LocoNet.Commands;

namespace Tellurian.Trains.Adapters.LocoNet;

public sealed partial class Adapter : ILoco
{
    private TaskCompletionSource<SlotData>? _pendingSlotRequest;
    private readonly object _slotLock = new();

    public async Task<bool> DriveAsync(Address address, Drive drive, CancellationToken cancellationToken = default)
    {
        var slot = await GetOrRequestSlotAsync(address, cancellationToken).ConfigureAwait(false);
        if (slot is null) return false;

        var speedStep = (byte)(drive.Speed.CurrentStep + (drive.Speed.CurrentStep > 0 ? 1 : 0));
        var sent = await SendAsync(new SetLocoSpeedCommand(slot.SlotNumber, speedStep), cancellationToken).ConfigureAwait(false);
        if (!sent) return false;

        var forward = drive.Direction == Direction.Forward;
        sent = await SendAsync(new SetLocoDirectionAndFunctionF0toF4Command(
            slot.SlotNumber, forward,
            slot.F0, slot.F1, slot.F2, slot.F3, slot.F4), cancellationToken).ConfigureAwait(false);
        if (sent)
            _slotDataCache[slot.SlotNumber] = slot.WithDirectionAndF0toF4(forward, slot.F0, slot.F1, slot.F2, slot.F3, slot.F4);

        return sent;
    }

    public async Task<bool> EmergencyStopAsync(Address address, CancellationToken cancellationToken = default)
    {
        var slot = await GetOrRequestSlotAsync(address, cancellationToken).ConfigureAwait(false);
        if (slot is null) return false;

        return await SendAsync(SetLocoSpeedCommand.Stop(slot.SlotNumber), cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> SetFunctionAsync(Address address, Function locoFunction, CancellationToken cancellationToken = default)
    {
        var slot = await GetOrRequestSlotAsync(address, cancellationToken).ConfigureAwait(false);
        if (slot is null) return false;

        var functionNumber = (int)locoFunction.Number;
        var isOn = locoFunction.IsOn;

        return functionNumber switch
        {
            <= 4 => await SetFunctionF0toF4Async(slot, functionNumber, isOn, cancellationToken).ConfigureAwait(false),
            <= 8 => await SetFunctionF5toF8Async(slot, functionNumber, isOn, cancellationToken).ConfigureAwait(false),
            <= 12 => await SetFunctionF9toF12Async(slot, functionNumber, isOn, cancellationToken).ConfigureAwait(false),
            _ => false
        };
    }

    private async Task<bool> SetFunctionF0toF4Async(SlotData slot, int function, bool isOn, CancellationToken cancellationToken)
    {
        var f0 = function == 0 ? isOn : slot.F0;
        var f1 = function == 1 ? isOn : slot.F1;
        var f2 = function == 2 ? isOn : slot.F2;
        var f3 = function == 3 ? isOn : slot.F3;
        var f4 = function == 4 ? isOn : slot.F4;

        var sent = await SendAsync(new SetLocoDirectionAndFunctionF0toF4Command(
            slot.SlotNumber, slot.Direction, f0, f1, f2, f3, f4), cancellationToken).ConfigureAwait(false);
        if (sent)
            _slotDataCache[slot.SlotNumber] = slot.WithDirectionAndF0toF4(slot.Direction, f0, f1, f2, f3, f4);
        return sent;
    }

    private async Task<bool> SetFunctionF5toF8Async(SlotData slot, int function, bool isOn, CancellationToken cancellationToken)
    {
        var f5 = function == 5 ? isOn : slot.F5;
        var f6 = function == 6 ? isOn : slot.F6;
        var f7 = function == 7 ? isOn : slot.F7;
        var f8 = function == 8 ? isOn : slot.F8;

        var sent = await SendAsync(new SetLocoFunctionF5toF8Command(
            slot.SlotNumber, f5, f6, f7, f8), cancellationToken).ConfigureAwait(false);
        if (sent)
            _slotDataCache[slot.SlotNumber] = slot.WithF5toF8(f5, f6, f7, f8);
        return sent;
    }

    private async Task<bool> SetFunctionF9toF12Async(SlotData slot, int function, bool isOn, CancellationToken cancellationToken)
    {
        var f9 = function == 9 && isOn;
        var f10 = function == 10 && isOn;
        var f11 = function == 11 && isOn;
        var f12 = function == 12 && isOn;

        return await SendAsync(new SetLocoFunctionF9toF12(
            slot.SlotNumber, f9, f10, f11, f12), cancellationToken).ConfigureAwait(false);
    }

    public async Task<LocoInfo?> GetLocoInfoAsync(Address address, CancellationToken cancellationToken = default)
    {
        var slot = await GetOrRequestSlotAsync(address, cancellationToken).ConfigureAwait(false);
        if (slot is null) return null;

        var speed = (byte)(slot.Speed > 1 ? slot.Speed - 1 : 0);
        var functionStates = new bool[29];
        functionStates[0] = slot.F0;
        functionStates[1] = slot.F1;
        functionStates[2] = slot.F2;
        functionStates[3] = slot.F3;
        functionStates[4] = slot.F4;
        functionStates[5] = slot.F5;
        functionStates[6] = slot.F6;
        functionStates[7] = slot.F7;
        functionStates[8] = slot.F8;

        return new LocoInfo
        {
            Address = address,
            Direction = slot.Direction ? Direction.Forward : Direction.Backward,
            Speed = Speed.Set126(speed),
            FunctionStates = functionStates
        };
    }

    private async Task<SlotData?> GetOrRequestSlotAsync(Address address, CancellationToken cancellationToken)
    {
        if (_addressToSlotCache.TryGetValue((ushort)address.Number, out var slotNumber) &&
            _slotDataCache.TryGetValue(slotNumber, out var cachedSlot))
        {
            return cachedSlot;
        }

        return await RequestSlotAsync(address, cancellationToken).ConfigureAwait(false);
    }

    private async Task<SlotData?> RequestSlotAsync(Address address, CancellationToken cancellationToken)
    {
        await _slotRequestSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var slotData = await SendAndAwaitSlotReplyAsync(
                new GetLocoAddressCommand(address),
                $"GetLocoAddressCommand for address {address.Number}",
                cancellationToken).ConfigureAwait(false);
            if (slotData is null) return null;

            // Strict command stations (e.g. Digitrax DCS210/240) silently drop speed and
            // function writes to a slot in COMMON/IDLE/FREE state. A null OPC_MOVE_SLOTS
            // (src == dst) promotes the slot to IN_USE. Lenient stations auto-promote
            // on the first write, so sending it unconditionally when not already IN_USE
            // is harmless and works on both.
            if (slotData.Status != SlotStatus.InUse)
            {
                var activated = await SendAndAwaitSlotReplyAsync(
                    MoveSlotCommand.Activate(slotData.SlotNumber),
                    $"MoveSlotCommand.Activate for slot {slotData.SlotNumber}",
                    cancellationToken).ConfigureAwait(false);
                if (activated is not null) slotData = activated;
            }

            return slotData;
        }
        finally
        {
            _slotRequestSemaphore.Release();
        }
    }

    private async Task<SlotData?> SendAndAwaitSlotReplyAsync(Command command, string description, CancellationToken cancellationToken)
    {
        var tcs = new TaskCompletionSource<SlotData>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_slotLock)
        {
            _pendingSlotRequest = tcs;
        }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(3));

            var sent = await SendAsync(command, cancellationToken).ConfigureAwait(false);
            if (!sent)
            {
                _logger.LogWarning("Failed to send {Description}", description);
                return null;
            }

            return await tcs.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("Timeout waiting for slot reply to {Description}", description);
            return null;
        }
        finally
        {
            lock (_slotLock)
            {
                _pendingSlotRequest = null;
            }
        }
    }
}
