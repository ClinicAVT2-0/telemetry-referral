# sensors.py
import asyncio
from datetime import datetime
import struct
from bleak import BleakClient
from .base_sensor import BLESensor


class PolarH10Sensor(BLESensor):
    HR_MEASUREMENT_UUID = "00002a37-0000-1000-8000-00805f9b34fb"
    BATTERY_LEVEL_UUID = "00002a19-0000-1000-8000-00805f9b34fb"

    def __init__(self, address: str, on_update):
        super().__init__(
            name="polar_h10", address=address, on_update=on_update, cooldown_sec=3.0
        )
        self.battery_pct = None

    def _parse_hr(self, _sender, data: bytearray) -> None:
        flags = data[0]
        hr_uint16 = bool(flags & 0x01)
        contact_supported = bool(flags & 0x04)
        contact_detected = bool(flags & 0x02)
        energy_present = bool(flags & 0x08)
        rr_present = bool(flags & 0x10)

        offset = 1
        if hr_uint16:
            hr_bpm = struct.unpack_from("<H", data, offset)[0]
            offset += 2
        else:
            hr_bpm = data[offset]
            offset += 1

        if energy_present:
            offset += 2

        rr_ms = []
        if rr_present:
            while offset + 1 < len(data):
                rr_raw = struct.unpack_from("<H", data, offset)[0]
                rr_ms.append(round((rr_raw / 1024.0) * 1000.0, 1))
                offset += 2

        self.emit(
            {
                "status": "streaming",
                "hr_bpm": hr_bpm,
                "rr_intervals_ms": rr_ms,
                "skin_contact": contact_detected if contact_supported else True,
                "battery_pct": self.battery_pct,
            }
        )

    async def run_session(
        self, client: BleakClient, disconnected_event: asyncio.Event
    ) -> None:
        try:
            batt = await client.read_gatt_char(self.BATTERY_LEVEL_UUID)
            self.battery_pct = int(batt[0])
        except Exception:
            self.battery_pct = None

        await client.start_notify(self.HR_MEASUREMENT_UUID, self._parse_hr)
        await disconnected_event.wait()  # Blocks until strap is removed


class OmronEvolvSensor(BLESensor):
    BP_MEASUREMENT_UUID = "00002a35-0000-1000-8000-00805f9b34fb"
    CURRENT_TIME_UUID = "00002a2b-0000-1000-8000-00805f9b34fb"

    def __init__(self, address: str, on_update):
        # Longer cooldown (6s) prevents reconnecting while Evolv powers down its radio
        super().__init__(
            name="omron_evolv", address=address, on_update=on_update, cooldown_sec=6.0
        )

    @staticmethod
    def _parse_sfloat(raw_bytes: bytes) -> float:
        val = int.from_bytes(raw_bytes, byteorder="little", signed=False)
        mantissa = val & 0x0FFF
        if mantissa >= 0x0800:
            mantissa -= 0x1000
        exponent = val >> 12
        if exponent >= 0x08:
            exponent -= 0x10
        return mantissa * (10**exponent)

    @staticmethod
    def _build_current_time() -> bytearray:
        now = datetime.now()
        return bytearray(
            struct.pack(
                "<HBBBBBBBB",
                now.year,
                now.month,
                now.day,
                now.hour,
                now.minute,
                now.second,
                now.isoweekday(),
                0,
                1,
            )
        )

    async def run_session(
        self, client: BleakClient, disconnected_event: asyncio.Event
    ) -> None:
        received_event = asyncio.Event()

        def _parse_bp(_sender, data: bytearray) -> None:
            flags = data[0]
            unit = "kPa" if (flags & 0x01) else "mmHg"
            has_timestamp = bool(flags & 0x02)
            has_pulse = bool(flags & 0x04)

            systolic = round(self._parse_sfloat(data[1:3]), 1)
            diastolic = round(self._parse_sfloat(data[3:5]), 1)
            map_val = round(self._parse_sfloat(data[5:7]), 1)
            offset = 7

            device_ts = None
            if has_timestamp:
                yr, mo, dy, hr, mn, sc = struct.unpack_from("<HBBBBB", data, offset)
                device_ts = f"{yr:04d}-{mo:02d}-{dy:02d}T{hr:02d}:{mn:02d}:{sc:02d}"
                offset += 7

            pulse = None
            if has_pulse:
                pulse = round(self._parse_sfloat(data[offset : offset + 2]), 0)

            self.emit(
                {
                    "status": "synced",
                    "systolic": systolic,
                    "diastolic": diastolic,
                    "map": map_val,
                    "unit": unit,
                    "pulse_bpm": pulse,
                    "device_timestamp": device_ts,
                }
            )
            received_event.set()

        # Writing Current Time completes bonding on macOS if not yet paired
        try:
            await client.write_gatt_char(
                self.CURRENT_TIME_UUID, self._build_current_time(), response=True
            )
        except Exception:
            pass

        await client.start_notify(self.BP_MEASUREMENT_UUID, _parse_bp)

        # Wait up to 8s for burst indications, plus 1.5s for any queued backlog
        try:
            await asyncio.wait_for(received_event.wait(), timeout=8.0)
            await asyncio.sleep(1.5)
        except asyncio.TimeoutError:
            pass

        if client.is_connected:
            try:
                await client.stop_notify(self.BP_MEASUREMENT_UUID)
            except Exception:
                pass