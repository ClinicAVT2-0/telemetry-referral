from abc import ABC, abstractmethod
import asyncio
from datetime import datetime
from typing import Any, Callable, Dict, Optional
from bleak import BleakClient
from bleak.backends.device import BLEDevice


class BLESensor(ABC):
    def __init__(
        self,
        name: str,
        address: str,
        on_update: Callable[[str, Dict[str, Any]], None],
        cooldown_sec: float = 3.0,
    ):
        self.name = name
        self.address = address.upper()
        self.on_update = on_update
        self.cooldown_sec = cooldown_sec
        self._busy = False  # Prevents duplicate tasks while connected or in cooldown

    @property
    def is_busy(self) -> bool:
        return self._busy

    def emit(self, payload: Dict[str, Any]) -> None:
        """Push normalized telemetry to the central aggregator."""
        record = {
            "sensor": self.name,
            "timestamp": datetime.now().isoformat(timespec="seconds"),
            **payload,
        }
        self.on_update(self.name, record)

    async def handle_device(self, device: BLEDevice) -> None:
        """Lifecycle wrapper called by the central scanner when this device advertises."""
        if self._busy:
            return
        self._busy = True
        disconnected_event = asyncio.Event()

        def _on_disconnect(_client: BleakClient) -> None:
            disconnected_event.set()

        try:
            async with BleakClient(
                device, timeout=15.0, disconnected_callback=_on_disconnect
            ) as client:
                await asyncio.sleep(0.3)  # Allow CoreBluetooth service discovery to settle
                if not client.is_connected:
                    return
                await self.run_session(client, disconnected_event)
        except Exception as e:
            print(f"[{self.name}] Session error: {e}")
        finally:
            await asyncio.sleep(self.cooldown_sec)
            self._busy = False

    @abstractmethod
    async def run_session(
        self, client: BleakClient, disconnected_event: asyncio.Event
    ) -> None:
        """Define whether this sensor streams continuously or burst-syncs and exits."""
        pass