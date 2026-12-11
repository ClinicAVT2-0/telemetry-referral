import os

from collections.abc import AsyncIterator
from contextlib import asynccontextmanager
from dataclasses import asdict
from typing import Literal

from mcp.server.mcpserver import MCPServer

from clock import now_mono_us
from guardrail import ClinicalAlert, ClinicalSafetyGuardrail
from ring_buffer import CircularTelemetryBuffer
from sources.ble_hardware import BleHardwareSource
from sources.simulator import ScenarioName, SimulatedDeviceSource

ecg_buffer = CircularTelemetryBuffer(sample_rate_hz=130.0, retention_seconds=3600)
spo2_buffer = CircularTelemetryBuffer(sample_rate_hz=1.0, retention_seconds=3600)
guardrail = ClinicalSafetyGuardrail()

use_ble = os.getenv("CLINICAVT_HARDWARE", "sim").strip().lower() == "ble"
if use_ble:
    source = BleHardwareSource(ecg_buffer=ecg_buffer, spo2_buffer=spo2_buffer, guardrail=guardrail)
else:
    source = SimulatedDeviceSource(ecg_buffer=ecg_buffer, spo2_buffer=spo2_buffer, guardrail=guardrail)

manual_alerts: list[ClinicalAlert] = []


@asynccontextmanager
async def lifespan(_app: MCPServer) -> AsyncIterator[None]:
    # Pre-seed a waiting-room SVT episode 4 minutes ago so retrospective queries work immediately
    if isinstance(source, SimulatedDeviceSource):
        source.seed_retrospective_svt(minutes_ago=4.0, duration_sec=45)
    await source.start()
    try:
        yield
    finally:
        await source.stop()


mcp = MCPServer(
    name="ClinicAVT-BDRE",
    lifespan=lifespan,
)


# --- MCP RESOURCES (Brief Section 3.2) ---


@mcp.resource("medical://devices/registry")
def get_device_registry() -> list[dict]:
    """JSON array of connected COTS medical peripherals, battery levels, and SQI scores."""
    return [asdict(dev) for dev in source.get_registry()]


@mcp.resource("medical://telemetry/vitals/latest")
def get_latest_vitals() -> dict:
    """Current vitals snapshot + active deterministic safety alerts for Objective SOAP population."""
    snap = source.get_latest_vitals()
    active = guardrail.evaluate(snap.t_mono_us, snap.hr_bpm, snap.spo2_pct, snap.sqi)
    all_alerts = [asdict(a) for a in (active + manual_alerts)]
    return {
        "t_mono_us": snap.t_mono_us,
        "scenario": source.scenario,
        "HR": snap.hr_bpm,
        "SpO2": snap.spo2_pct,
        "BP_sys": snap.bp_sys,
        "BP_dia": snap.bp_dia,
        "SQI": snap.sqi,
        "alerts": all_alerts,
    }


@mcp.resource("medical://telemetry/cardiac/stream")
def get_cardiac_stream() -> dict:
    """Rolling array of recent 130 Hz ECG values for live workstation waveform rendering."""
    recent = ecg_buffer.latest_n(260)  # Last 2.0 seconds @ 130 Hz
    return {
        "sample_rate_hz": 130,
        "samples": [asdict(s) for s in recent],
    }


# --- MCP TOOLS (Brief Section 3.2 + Client Demo Control) ---


@mcp.tool()
async def trigger_device_reading(
    device_type: Literal["blood_pressure", "stethoscope"],
) -> dict:
    """Commands a peripheral (Omron Evolv cuff or Littmann CORE stethoscope) to capture a reading."""
    return await source.trigger_reading(device_type)


@mcp.tool()
def query_telemetry_window(
    metric: Literal["ecg", "spo2"],
    start_time: int,
    duration: int,
) -> dict:
    """Fetches a historical slice from the circular ring buffer (start_time in us, duration in seconds)."""
    buf = ecg_buffer if metric == "ecg" else spo2_buffer
    samples = buf.query_window(start_time_us=start_time, duration_seconds=duration)
    return {
        "metric": metric,
        "start_time_us": start_time,
        "duration_s": duration,
        "count": len(samples),
        "samples": [asdict(s) for s in samples],
    }


@mcp.tool()
def dispatch_clinical_alert(
    severity: Literal["CRITICAL", "WARNING"],
    condition: str,
    evidence: dict,
) -> dict:
    """Triggers visual/auditory alarms on the WinUI 3 UI and queues referral context."""
    alert = ClinicalAlert(
        severity=severity,
        condition=condition,
        t_mono_us=now_mono_us(),
        evidence=evidence,
    )
    manual_alerts.append(alert)
    return {"dispatched": True, "alert": asdict(alert)}


@mcp.tool()
def set_clinical_scenario(scenario: ScenarioName) -> dict:
    """Switches the simulated patient telemetry stream for client walkthrough demonstrations."""
    manual_alerts.clear()
    if isinstance(source, SimulatedDeviceSource): source.set_scenario(scenario)
    return {
        "status": "updated",
        "active_scenario": scenario,
        "t_mono_us": now_mono_us(),
    }


if __name__ == "__main__":
    mcp.run(transport="streamable-http", host="127.0.0.1", port=8765)