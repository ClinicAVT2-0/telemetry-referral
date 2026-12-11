# telemetry_hub.py
import asyncio
import json
from typing import Any, Dict
from bleak import BleakScanner
from .sensors import OmronEvolvSensor, PolarH10Sensor


class TelemetryHub:
    def __init__(self):
        self.latest_state: Dict[str, Any] = {}
        self.sensors = {
            sensor.address: sensor
            for sensor in [
                PolarH10Sensor(
                    address="51C6189C-250C-55CD-C232-20F11E0804D4",
                    on_update=self.handle_sensor_update,
                ),
                OmronEvolvSensor(
                    address="C8B716F7-CC6B-6DC9-2BA8-FE2545D4BEB6",
                    on_update=self.handle_sensor_update,
                ),
            ]
        }

    def handle_sensor_update(self, sensor_name: str, data: Dict[str, Any]) -> None:
        self.latest_state[sensor_name] = data
        # Outputs the combined latest snapshot across all active sensors
        print(json.dumps(self.latest_state))

    def _detection_callback(self, device, _advertisement_data) -> None:
        sensor = self.sensors.get(device.address.upper())
        if sensor and not sensor.is_busy:
            asyncio.create_task(sensor.handle_device(device))

    async def run(self) -> None:
        print("Starting ClinicAVT BLE Telemetry Hub (Ctrl+C to stop)...")
        async with BleakScanner(detection_callback=self._detection_callback):
            while True:
                await asyncio.sleep(1.0)


if __name__ == "__main__":
    hub = TelemetryHub()
    try:
        asyncio.run(hub.run())
    except KeyboardInterrupt:
        print("\nTelemetry Hub stopped.")