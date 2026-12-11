import asyncio
import os
from typing import Any, Literal

from bleak import BleakScanner
from bleak.backends.device import BLEDevice

from clock import now_mono_us
from guardrail import ClinicalSafetyGuardrail
from ring_buffer import CircularTelemetryBuffer
from .base import DeviceInfo, DeviceSource, VitalsSnapshot
from .sensors import OmronEvolvSensor, PolarH10Sensor
from .simulator import synthesize_ecg_mv

HEART_RATE_SERVICE_UUID = "0000180d-0000-1000-8000-00805f9b34fb"
BLOOD_PRESSURE_SERVICE_UUID = "00001810-0000-1000-8000-00805f9b34fb"


class BleHardwareSource(DeviceSource):
    """Bridges real Bleak BLE sensors (Polar H10, Omron Evolv) into the BDRE ring buffers."""

    def __init__(
        self,
        ecg_buffer: CircularTelemetryBuffer,
        spo2_buffer: CircularTelemetryBuffer,
        guardrail: ClinicalSafetyGuardrail,
    ) -> None:
        self._ecg_buffer = ecg_buffer
        self._spo2_buffer = spo2_buffer
        self._guardrail = guardrail

        self._polar_addr = os.getenv("CLINICAVT_POLAR_ADDR", "").strip().upper()
        self._omron_addr = os.getenv("CLINICAVT_OMRON_ADDR", "").strip().upper()

        self._polar = PolarH10Sensor(
            address=self._polar_addr or "AUTO",
            on_update=self._on_sensor_update,
        )
        self._omron = OmronEvolvSensor(
            address=self._omron_addr or "AUTO",
            on_update=self._on_sensor_update,
        )

        # Live physiological state (updated asynchronously by BLE callbacks)
        self.scenario: str = "live_ble"
        self.hr_bpm: int = 0
        self.spo2_pct: int = 98  # Fallback baseline until BLE pulse oximeter is paired
        self.bp_sys: int = 0
        self.bp_dia: int = 0
        self.sqi: float = 0.0

        self._polar_connected: bool = False
        self._omron_last_sync_us: int = 0
        self._bp_sync_event = asyncio.Event()

        self._running = False
        self._scan_task: asyncio.Task | None = None
        self._ecg_task: asyncio.Task | None = None

    def _on_sensor_update(self, sensor_name: str, data: dict[str, Any]) -> None:
        t_us = now_mono_us()
        if sensor_name == "polar_h10":
            self._polar_connected = True
            self.hr_bpm = int(data.get("hr_bpm", self.hr_bpm))
            skin_contact = bool(data.get("skin_contact", True))
            self.sqi = 0.96 if (skin_contact and self.hr_bpm > 0) else 0.25

            self._spo2_buffer.append(t_us, float(self.spo2_pct), sqi=self.sqi)
            if self.hr_bpm > 0:
                self._guardrail.evaluate(t_us, self.hr_bpm, self.spo2_pct, self.sqi)

        elif sensor_name == "omron_evolv":
            self.bp_sys = int(round(float(data.get("systolic", self.bp_sys))))
            self.bp_dia = int(round(float(data.get("diastolic", self.bp_dia))))
            self._omron_last_sync_us = t_us
            self._bp_sync_event.set()

    def _matches_polar(self, device: BLEDevice, adv_data: Any) -> bool:
        if self._polar_addr and self._polar_addr != "AUTO":
            return device.address.upper() == self._polar_addr
        uuids = {u.lower() for u in (getattr(adv_data, "service_uuids", None) or [])}
        name = (device.name or "").lower()
        return HEART_RATE_SERVICE_UUID in uuids and "polar" in name

    def _matches_omron(self, device: BLEDevice, adv_data: Any) -> bool:
        if self._omron_addr and self._omron_addr != "AUTO":
            return device.address.upper() == self._omron_addr
        uuids = {u.lower() for u in (getattr(adv_data, "service_uuids", None) or [])}
        name = (device.name or "").lower()
        # Match Blood Pressure Service (0x1810) OR Omron Evolv's specific advertising prefix
        return BLOOD_PRESSURE_SERVICE_UUID in uuids or name.startswith("blesmart_0000") or "hem-7600t" in name

    def _detection_callback(self, device: BLEDevice, adv_data: Any) -> None:
        if self._matches_polar(device, adv_data) and not self._polar.is_busy:
            asyncio.create_task(self._run_polar_session(device))
        elif self._matches_omron(device, adv_data) and not self._omron.is_busy:
            asyncio.create_task(self._omron.handle_device(device))

    async def _run_polar_session(self, device: BLEDevice) -> None:
        try:
            await self._polar.handle_device(device)
        finally:
            self._polar_connected = False
            self.sqi = 0.0

    async def _ecg_render_loop(self) -> None:
        """Synthesizes a phase-locked 130 Hz trace driven by real Polar H10 BPM until raw PMD ECG is enabled."""
        dt = 1.0 / 130.0
        t_sec = 0.0
        while self._running:
            t_us = now_mono_us()
            if self._polar_connected and self.hr_bpm > 0:
                noisy = self.sqi < 0.85
                mv, is_r_peak = synthesize_ecg_mv(t_sec, self.hr_bpm, noisy=noisy)
                self._ecg_buffer.append(t_us, mv, sqi=self.sqi)
                if is_r_peak and not noisy:
                    self._guardrail.record_r_peak(t_us)
            t_sec += dt
            await asyncio.sleep(dt)

    async def _scanner_loop(self) -> None:
        async with BleakScanner(detection_callback=self._detection_callback):
            while self._running:
                await asyncio.sleep(1.0)

    async def start(self) -> None:
        if self._running:
            return
        self._running = True
        self._scan_task = asyncio.create_task(self._scanner_loop())
        self._ecg_task = asyncio.create_task(self._ecg_render_loop())

    async def stop(self) -> None:
        self._running = False
        for task in (self._scan_task, self._ecg_task):
            if task:
                task.cancel()
                try:
                    await task
                except asyncio.CancelledError:
                    pass

    def get_registry(self) -> list[DeviceInfo]:
        return [
            DeviceInfo(
                "polar-h10",
                "Polar H10 ECG Strap",
                "BLE GATT 0x180D",
                self._polar.battery_pct or 0,
                self.sqi,
                self._polar_connected,
            ),
            DeviceInfo(
                "omron-evolv",
                "Omron Evolv BP Cuff",
                "BLE GATT 0x1810",
                100,
                1.0 if self.bp_sys > 0 else 0.0,
                self._omron.is_busy or self.bp_sys > 0,
            ),
            DeviceInfo("littmann-core", "Littmann CORE Stethoscope", "USB UAC / BLE", 0, 0.0, False),
        ]

    def get_latest_vitals(self) -> VitalsSnapshot:
        return VitalsSnapshot(
            t_mono_us=now_mono_us(),
            hr_bpm=self.hr_bpm,
            spo2_pct=self.spo2_pct,
            bp_sys=self.bp_sys,
            bp_dia=self.bp_dia,
            sqi=self.sqi,
        )

    async def trigger_reading(
        self, device_type: Literal["blood_pressure", "stethoscope"]
    ) -> dict:
        t_us = now_mono_us()
        if device_type == "blood_pressure":
            self._bp_sync_event.clear()
            # Wait up to 20s for the user to press Start/BT on the Omron Evolv cuff
            try:
                await asyncio.wait_for(self._bp_sync_event.wait(), timeout=20.0)
            except asyncio.TimeoutError:
                pass

            map_val = round(self.bp_dia + (self.bp_sys - self.bp_dia) / 3.0) if self.bp_sys else 0
            return {
                "device": "Omron Evolv",
                "BP_sys": self.bp_sys,
                "BP_dia": self.bp_dia,
                "MAP": map_val,
                "t_mono_us": self._omron_last_sync_us or t_us,
            }

        return {
            "device": "Littmann CORE Digital Stethoscope",
            "sample_rate_hz": 4000,
            "finding": "Connect Littmann CORE via USB/BLE to capture auscultation",
            "t_mono_us": t_us,
        }