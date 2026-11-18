"use client";

import React, { useCallback, useEffect, useMemo, useRef, useState } from "react";
import {
  Activity,
  CheckCircle2,
  Cpu,
  KeyRound,
  MapPin,
  RefreshCw,
  Send,
  ShieldAlert,
  ShieldCheck,
  Smartphone,
  X,
} from "lucide-react";
import {
  DEFAULT_GEO_EPSILON,
  PlanarLaplaceResult,
  applyPlanarLaplace,
  buildCanonicalPayload,
  classifyKinematicState,
  computeVariance,
  derivePublicKeyDto,
  extractGaitFeatures,
  generateSchnorrProof,
  generateSyntheticWaveform,
  getCurrentEpochBucket,
  kinematicStateLabel,
  randomScalar,
} from "@/lib/clientCryptoAndDsp";
import {
  API_BASE_URL,
  HexCellStateDto,
  KinematicState,
  PoiStateDto,
  TelemetryIngestResponseDto,
  TelemetryPacketDto,
  postTelemetry,
} from "@/lib/pulseClient";

interface FieldSensorModalProps {
  open: boolean;
  onClose: () => void;
  hexCells: HexCellStateDto[];
  pois: PoiStateDto[];
  defaultHexId?: string | null;
}

type SensorSourceMode = "synthetic" | "device";

interface PresetOption {
  state: KinematicState;
  label: string;
  subtitle: string;
}

const PRESETS: PresetOption[] = [
  { state: KinematicState.Idle, label: "Idle", subtitle: "Parado" },
  { state: KinematicState.Queueing, label: "Fila", subtitle: "Micro-passos" },
  {
    state: KinematicState.Walking,
    label: "Caminhada",
    subtitle: "1.5 Hz passo",
  },
  {
    state: KinematicState.InTransit,
    label: "Biarticulado",
    subtitle: "5.2 Hz chassi",
  },
];

const CURITIBA_FALLBACK = {
  hexId: "HEX-0-0",
  lat: -25.4284,
  lon: -49.2733,
};

export default function FieldSensorModal({
  open,
  onClose,
  hexCells,
  pois,
  defaultHexId,
}: FieldSensorModalProps) {
  const canvasRef = useRef<HTMLCanvasElement | null>(null);
  const phaseRef = useRef<number>(0);
  const deviceBufferRef = useRef<number[]>(new Array(64).fill(9.81));

  const [sourceMode, setSourceMode] = useState<SensorSourceMode>("synthetic");
  const [preset, setPreset] = useState<KinematicState>(KinematicState.Queueing);
  const [noiseLevel, setNoiseLevel] = useState<number>(0.25);

  const [devicePermissionState, setDevicePermissionState] = useState<
    "idle" | "active" | "denied" | "unsupported"
  >("idle");
  const [deviceSampleCount, setDeviceSampleCount] = useState<number>(0);

  const [selectedHexId, setSelectedHexId] = useState<string>(
    defaultHexId ?? CURITIBA_FALLBACK.hexId
  );

  const [accel64, setAccel64] = useState<number[]>(() =>
    new Array<number>(64).fill(9.81)
  );
  const [rssiDbm, setRssiDbm] = useState<number[]>(() =>
    new Array<number>(12).fill(-72)
  );

  const [secretKeyX, setSecretKeyX] = useState<bigint>(1n);
  const [laplaceOffset, setLaplaceOffset] = useState<PlanarLaplaceResult>({
    noisyLat: CURITIBA_FALLBACK.lat,
    noisyLon: CURITIBA_FALLBACK.lon,
    radiusMeters: 0,
  });

  const [submitting, setSubmitting] = useState<boolean>(false);
  const [lastPacket, setLastPacket] = useState<TelemetryPacketDto | null>(null);
  const [lastCanonical, setLastCanonical] = useState<string | null>(null);
  const [ingestResult, setIngestResult] =
    useState<TelemetryIngestResponseDto | null>(null);
  const [submitError, setSubmitError] = useState<string | null>(null);

  const wasOpenRef = useRef<boolean>(false);
  const submittingRef = useRef<boolean>(false);
  const submitEpochRef = useRef<number>(0);

  // Initialize cryptographic key on client mount
  useEffect(() => {
    setSecretKeyX(randomScalar());
  }, []);

  // Sync default hexId and clear stale receipt state when modal transitions to open
  useEffect(() => {
    if (open && !wasOpenRef.current) {
      submitEpochRef.current += 1;
      setIngestResult(null);
      setSubmitError(null);
      setLastPacket(null);
      setLastCanonical(null);
      if (defaultHexId) {
        setSelectedHexId(defaultHexId);
      } else if (hexCells.length > 0) {
        setSelectedHexId((prev) =>
          hexCells.some((h) => h.hexId === prev) ? prev : hexCells[0].hexId
        );
      }
    } else if (!open && wasOpenRef.current) {
      submitEpochRef.current += 1;
    }
    wasOpenRef.current = open;
  }, [open, defaultHexId, hexCells]);

  const targetHex = useMemo(() => {
    return (
      hexCells.find((h) => h.hexId === selectedHexId) ??
      hexCells[0] ?? {
        hexId: CURITIBA_FALLBACK.hexId,
        centerLat: CURITIBA_FALLBACK.lat,
        centerLon: CURITIBA_FALLBACK.lon,
      }
    );
  }, [hexCells, selectedHexId]);

  const targetPoi = useMemo(() => {
    return pois.find((p) => p.hexId === targetHex.hexId) ?? null;
  }, [pois, targetHex.hexId]);

  const regenerateGeoNoise = useCallback(() => {
    try {
      setLaplaceOffset(
        applyPlanarLaplace(
          targetHex.centerLat,
          targetHex.centerLon,
          DEFAULT_GEO_EPSILON
        )
      );
    } catch {
      setLaplaceOffset(
        applyPlanarLaplace(
          CURITIBA_FALLBACK.lat,
          CURITIBA_FALLBACK.lon,
          DEFAULT_GEO_EPSILON
        )
      );
    }
  }, [targetHex.centerLat, targetHex.centerLon]);

  useEffect(() => {
    if (open) {
      regenerateGeoNoise();
    }
  }, [open, regenerateGeoNoise]);

  // Synthetic 16 Hz / streaming waveform loop
  useEffect(() => {
    if (!open || sourceMode !== "synthetic") return;

    const tick = () => {
      phaseRef.current += 0.45;
      const sample = generateSyntheticWaveform(
        preset,
        noiseLevel,
        phaseRef.current
      );
      setAccel64(sample.accel64);
      setRssiDbm(sample.rssiDbm);
    };

    tick();
    const timer = setInterval(tick, 180);
    return () => clearInterval(timer);
  }, [open, sourceMode, preset, noiseLevel]);

  // Real DeviceMotionEvent capture
  useEffect(() => {
    if (!open || sourceMode !== "device") return;
    if (typeof window === "undefined" || !("DeviceMotionEvent" in window)) {
      setDevicePermissionState("unsupported");
      return;
    }

    deviceBufferRef.current = new Array<number>(64).fill(9.81);
    setDeviceSampleCount(0);
    setAccel64([...deviceBufferRef.current]);

    let active = true;
    const handleMotion = (event: DeviceMotionEvent) => {
      if (!active) return;
      const acc = event.accelerationIncludingGravity ?? event.acceleration;
      if (!acc) return;
      const x = acc.x ?? 0;
      const y = acc.y ?? 0;
      const z = acc.z ?? 9.81;
      const mag = Math.hypot(x, y, z);
      const clampedMag = Number.isFinite(mag)
        ? Math.min(1e4, Math.max(-1e4, mag))
        : 9.81;
      const buf = deviceBufferRef.current;
      buf.push(clampedMag);
      if (buf.length > 64) buf.shift();
      setDeviceSampleCount((c) => c + 1);
      setAccel64([...buf]);
    };

    window.addEventListener("devicemotion", handleMotion);
    setDevicePermissionState("active");

    return () => {
      active = false;
      window.removeEventListener("devicemotion", handleMotion);
    };
  }, [open, sourceMode]);

  const requestDeviceMotion = async () => {
    if (typeof window === "undefined" || !("DeviceMotionEvent" in window)) {
      setDevicePermissionState("unsupported");
      setSourceMode("device");
      return;
    }

    const dme = DeviceMotionEvent as unknown as {
      requestPermission?: () => Promise<"granted" | "denied">;
    };

    if (typeof dme.requestPermission === "function") {
      try {
        const res = await dme.requestPermission();
        if (res === "granted") {
          setSourceMode("device");
          setDevicePermissionState("active");
        } else {
          setDevicePermissionState("denied");
        }
      } catch {
        setDevicePermissionState("denied");
      }
    } else {
      setSourceMode("device");
      setDevicePermissionState("active");
    }
  };

  const magVariance = useMemo(() => computeVariance(accel64), [accel64]);
  const features = useMemo(
    () => extractGaitFeatures(accel64, magVariance),
    [accel64, magVariance]
  );
  const classifiedState = useMemo(
    () => classifyKinematicState(features, magVariance),
    [features, magVariance]
  );
  const publicKey = useMemo(() => derivePublicKeyDto(secretKeyX), [secretKeyX]);

  // Draw live 32-bin / 64-bar FFT spectrum + time-domain sparkline on <canvas>
  useEffect(() => {
    if (!open) return;
    const canvas = canvasRef.current;
    if (!canvas) return;
    const ctx = canvas.getContext("2d");
    if (!ctx) return;

    const drawSpectrum = () => {
      const dpr = window.devicePixelRatio || 1;
      const width = canvas.clientWidth || 520;
      const height = canvas.clientHeight || 190;
      if (width < 48 || height < 48) return;

      if (canvas.width !== Math.floor(width * dpr)) {
        canvas.width = Math.floor(width * dpr);
      }
      if (canvas.height !== Math.floor(height * dpr)) {
        canvas.height = Math.floor(height * dpr);
      }

      ctx.save();
      ctx.scale(dpr, dpr);
      ctx.clearRect(0, 0, width, height);

      // Background grid
      ctx.fillStyle = "#090B10";
      ctx.fillRect(0, 0, width, height);

      const plotTop = 36;
      const plotBottom = height - 22;
      const plotHeight = plotBottom - plotTop;
      const padX = 12;
      const plotWidth = width - padX * 2;
      if (plotWidth <= 0 || plotHeight <= 0) {
        ctx.restore();
        return;
      }

      // Band highlight zones (64 bars representing 32 bins interpolated across 0..8 Hz)
      const barCount = 64;
      const barSlot = plotWidth / barCount;

      // Step band 0.5 - 2.25 Hz -> bins 2..9 -> bars 4..19
      const stepX0 = padX + 4 * barSlot;
      const stepW = 16 * barSlot;
      ctx.fillStyle = "rgba(6, 182, 212, 0.08)";
      ctx.fillRect(stepX0, plotTop, stepW, plotHeight);

      // Chassis band 3.5 - 7.5 Hz -> bins 14..30 -> bars 28..61
      const chassisX0 = padX + 28 * barSlot;
      const chassisW = 34 * barSlot;
      ctx.fillStyle = "rgba(245, 158, 11, 0.08)";
      ctx.fillRect(chassisX0, plotTop, chassisW, plotHeight);

      // Subtle horizontal grid lines
      ctx.strokeStyle = "#1F2A3D";
      ctx.lineWidth = 1;
      for (let g = 0; g <= 3; g++) {
        const gy = plotTop + (plotHeight * g) / 3;
        ctx.beginPath();
        ctx.moveTo(padX, gy);
        ctx.lineTo(width - padX, gy);
        ctx.stroke();
      }

      // Time-domain waveform sparkline across top strip (0..30px)
      let minA = Infinity;
      let maxA = -Infinity;
      for (let i = 0; i < accel64.length; i++) {
        if (accel64[i] < minA) minA = accel64[i];
        if (accel64[i] > maxA) maxA = accel64[i];
      }
      const spanA = Math.max(0.2, maxA - minA);
      ctx.strokeStyle = "#38BDF8";
      ctx.lineWidth = 1.25;
      ctx.beginPath();
      for (let i = 0; i < accel64.length; i++) {
        const sx = padX + (i / Math.max(1, accel64.length - 1)) * plotWidth;
        const sy = 26 - ((accel64[i] - minA) / spanA) * 18;
        if (i === 0) ctx.moveTo(sx, sy);
        else ctx.lineTo(sx, sy);
      }
      ctx.stroke();

      // Expand 32 bins to 64 crisp spectrum bars via linear interpolation
      const spec = features.spectrum32;
      const bars64 = new Array<number>(barCount);
      let maxMag = 0.25;
      for (let b = 0; b < barCount; b++) {
        const binPos = (b / (barCount - 1)) * 31;
        const lo = Math.floor(binPos);
        const hi = Math.min(31, lo + 1);
        const frac = binPos - lo;
        const val = spec[lo] * (1 - frac) + spec[hi] * frac;
        bars64[b] = val;
        if (val > maxMag) maxMag = val;
      }

      for (let b = 0; b < barCount; b++) {
        const freqHz = (b / (barCount - 1)) * 7.75;
        const norm = Math.min(1, bars64[b] / maxMag);
        const barH = Math.max(2, norm * (plotHeight - 6));
        const bx = padX + b * barSlot + 1;
        const bw = Math.max(1.5, barSlot - 2);
        const by = plotBottom - barH;

        if (freqHz >= 0.5 && freqHz <= 2.25) {
          ctx.fillStyle = "#06B6D4";
        } else if (freqHz >= 3.5 && freqHz <= 7.5) {
          ctx.fillStyle = "#F59E0B";
        } else {
          ctx.fillStyle = "#475569";
        }
        ctx.fillRect(bx, by, bw, barH);
      }

      // Labels
      ctx.fillStyle = "#94A3B8";
      ctx.font = "10px ui-monospace, SFMono-Regular, monospace";
      ctx.fillText("ACCEL 16Hz (64 pts)", padX, 11);
      ctx.fillStyle = "#22D3EE";
      ctx.fillText("Passo 0.5–2.25 Hz", stepX0 + 4, plotTop + 12);
      ctx.fillStyle = "#FBBF24";
      ctx.fillText("Chassi 3.5–7.5 Hz", chassisX0 + 4, plotTop + 12);

      ctx.fillStyle = "#64748B";
      for (let hz = 0; hz <= 8; hz += 2) {
        const lx = padX + (hz / 8) * (plotWidth - 18);
        ctx.fillText(`${hz}Hz`, lx, height - 6);
      }

      ctx.restore();
    };

    drawSpectrum();

    let observer: ResizeObserver | null = null;
    if (typeof ResizeObserver !== "undefined") {
      observer = new ResizeObserver(() => drawSpectrum());
      observer.observe(canvas);
    }

    return () => {
      observer?.disconnect();
    };
  }, [open, accel64, features]);

  if (!open) return null;

  const handleSignAndSend = async () => {
    if (submittingRef.current) return;
    submittingRef.current = true;
    const epoch = ++submitEpochRef.current;
    setSubmitting(true);
    setSubmitError(null);
    setIngestResult(null);
    try {
      const freshGeo = applyPlanarLaplace(
        targetHex.centerLat,
        targetHex.centerLon,
        DEFAULT_GEO_EPSILON
      );
      if (submitEpochRef.current !== epoch) return;
      setLaplaceOffset(freshGeo);

      const epochBucket = getCurrentEpochBucket(60);
      const canonical = buildCanonicalPayload(
        targetHex.hexId,
        freshGeo.noisyLat,
        freshGeo.noisyLon,
        classifiedState,
        epochBucket,
        targetPoi?.id ?? null,
        null,
        magVariance,
        accel64,
        rssiDbm
      );
      const proof = await generateSchnorrProof(
        secretKeyX,
        canonical,
        targetHex.hexId,
        epochBucket
      );
      if (submitEpochRef.current !== epoch) return;

      const packet: TelemetryPacketDto = {
        hexId: targetHex.hexId,
        targetPoiId: targetPoi?.id ?? null,
        targetVehicleId: null,
        noisyLat: freshGeo.noisyLat,
        noisyLon: freshGeo.noisyLon,
        accelMagnitude64: accel64,
        magVariance,
        rssiSamplesDbm: rssiDbm,
        clientClassifiedState: classifiedState,
        proof,
      };

      setLastPacket(packet);
      setLastCanonical(canonical);

      const res = await postTelemetry(packet);
      if (submitEpochRef.current !== epoch) return;
      setIngestResult(res);
    } catch (err) {
      if (submitEpochRef.current !== epoch) return;
      setSubmitError(
        err instanceof Error ? err.message : "Erro ao enviar telemetria."
      );
    } finally {
      submittingRef.current = false;
      setSubmitting(false);
    }
  };

  const handleReplaySybil = async () => {
    if (!lastPacket || submittingRef.current) return;
    submittingRef.current = true;
    const epoch = ++submitEpochRef.current;
    setSubmitting(true);
    setSubmitError(null);
    setIngestResult(null);
    try {
      const res = await postTelemetry(lastPacket);
      if (submitEpochRef.current !== epoch) return;
      setIngestResult(res);
    } catch (err) {
      if (submitEpochRef.current !== epoch) return;
      setSubmitError(
        err instanceof Error ? err.message : "Erro ao testar replay Sybil."
      );
    } finally {
      submittingRef.current = false;
      setSubmitting(false);
    }
  };

  const handleTamperProofTest = async () => {
    if (submittingRef.current) return;
    submittingRef.current = true;
    const epoch = ++submitEpochRef.current;
    setSubmitting(true);
    setSubmitError(null);
    setIngestResult(null);
    try {
      const epochBucket = getCurrentEpochBucket(60);
      const canonical = buildCanonicalPayload(
        targetHex.hexId,
        laplaceOffset.noisyLat,
        laplaceOffset.noisyLon,
        classifiedState,
        epochBucket,
        targetPoi?.id ?? null,
        null,
        magVariance,
        accel64,
        rssiDbm
      );
      const proof = await generateSchnorrProof(
        secretKeyX,
        canonical,
        targetHex.hexId,
        epochBucket
      );
      if (submitEpochRef.current !== epoch) return;

      const tamperedLat =
        laplaceOffset.noisyLat > 89
          ? Number((laplaceOffset.noisyLat - 0.0042).toFixed(6))
          : Number((laplaceOffset.noisyLat + 0.0042).toFixed(6));

      // Tamper noisyLat after generating Schnorr signature so backend verification rejects it
      const tamperedPacket: TelemetryPacketDto = {
        hexId: targetHex.hexId,
        targetPoiId: targetPoi?.id ?? null,
        targetVehicleId: null,
        noisyLat: tamperedLat,
        noisyLon: laplaceOffset.noisyLon,
        accelMagnitude64: accel64,
        magVariance,
        rssiSamplesDbm: rssiDbm,
        clientClassifiedState: classifiedState,
        proof,
      };
      setLastCanonical(`${canonical} [ADULTERADO]`);
      const res = await postTelemetry(tamperedPacket);
      if (submitEpochRef.current !== epoch) return;
      setIngestResult(res);
    } catch (err) {
      if (submitEpochRef.current !== epoch) return;
      setSubmitError(
        err instanceof Error ? err.message : "Erro ao testar adulteração."
      );
    } finally {
      submittingRef.current = false;
      setSubmitting(false);
    }
  };

  return (
    <div
      className="fixed inset-0 z-50 flex items-center justify-center bg-black/75 p-4 backdrop-blur-sm"
      role="dialog"
      aria-modal="true"
      aria-labelledby="field-sensor-title"
    >
      <div className="flex max-h-[92vh] w-full max-w-3xl flex-col overflow-hidden rounded-xl border border-tactical-border bg-tactical-panel shadow-2xl">
        {/* Header */}
        <div className="flex items-center justify-between border-b border-tactical-border px-5 py-3.5">
          <div className="flex items-center gap-2.5">
            <div className="flex h-8 w-8 items-center justify-center rounded-lg border border-cyan-500/40 bg-cyan-500/10 text-cyan-400">
              <Cpu className="h-4 w-4" />
            </div>
            <div>
              <h2
                id="field-sensor-title"
                className="text-sm font-semibold text-slate-100"
              >
                Sensor de Campo Edge — DSP & Prova NIZK P-256
              </h2>
              <p className="font-mono text-[11px] text-slate-400">
                FFT Radix-2 (64 pts) · Geo-Indistinguibilidade Planar Laplace (ε=
                {DEFAULT_GEO_EPSILON}) · Schnorr Nullifier
              </p>
            </div>
          </div>
          <button
            type="button"
            onClick={onClose}
            aria-label="Fechar modal"
            className="rounded-md border border-tactical-border bg-tactical-surface p-1.5 text-slate-400 transition hover:border-slate-500 hover:text-slate-100"
          >
            <X className="h-4 w-4" />
          </button>
        </div>

        {/* Body */}
        <div className="flex-1 space-y-4 overflow-y-auto p-5">
          {/* Source Switcher & Target Hex */}
          <div className="grid gap-3 md:grid-cols-2">
            <div className="rounded-lg border border-tactical-border bg-tactical-surface/70 p-3">
              <div className="text-[11px] font-medium uppercase tracking-wider text-slate-400">
                Fonte Inercial (Acelerômetro 16 Hz)
              </div>
              <div className="mt-2 flex gap-2">
                <button
                  type="button"
                  onClick={() => setSourceMode("synthetic")}
                  className={`flex flex-1 items-center justify-center gap-1.5 rounded-md border px-2.5 py-1.5 text-xs font-medium transition ${
                    sourceMode === "synthetic"
                      ? "border-cyan-500/80 bg-cyan-500/15 text-cyan-200"
                      : "border-tactical-border bg-obsidian/60 text-slate-400 hover:text-slate-200"
                  }`}
                >
                  <Activity className="h-3.5 w-3.5" />
                  <span>Sintético Desktop</span>
                </button>
                <button
                  type="button"
                  onClick={requestDeviceMotion}
                  className={`flex flex-1 items-center justify-center gap-1.5 rounded-md border px-2.5 py-1.5 text-xs font-medium transition ${
                    sourceMode === "device"
                      ? "border-amber-500/80 bg-amber-500/15 text-amber-200"
                      : "border-tactical-border bg-obsidian/60 text-slate-400 hover:text-slate-200"
                  }`}
                >
                  <Smartphone className="h-3.5 w-3.5" />
                  <span>DeviceMotion Real</span>
                </button>
              </div>
              {sourceMode === "device" && (
                <div className="mt-2 font-mono text-[10px] text-slate-400">
                  {devicePermissionState === "unsupported"
                    ? "DeviceMotionEvent indisponível neste navegador."
                    : devicePermissionState === "denied"
                      ? "Permissão de sensor negada pelo dispositivo."
                      : `Escutando acelerômetro físico · amostras capturadas: ${deviceSampleCount}`}
                </div>
              )}
            </div>

            <div className="rounded-lg border border-tactical-border bg-tactical-surface/70 p-3">
              <div className="flex items-center justify-between">
                <span className="text-[11px] font-medium uppercase tracking-wider text-slate-400">
                  Célula Hexagonal Alvo
                </span>
                <button
                  type="button"
                  onClick={regenerateGeoNoise}
                  className="flex items-center gap-1 font-mono text-[10px] text-cyan-400 hover:text-cyan-300"
                >
                  <RefreshCw className="h-3 w-3" />
                  <span>Sortear Laplace</span>
                </button>
              </div>
              <select
                value={targetHex.hexId}
                onChange={(e) => setSelectedHexId(e.target.value)}
                className="mt-2 w-full rounded-md border border-tactical-border bg-obsidian px-2.5 py-1.5 font-mono text-xs text-slate-100 focus:border-cyan-500 focus:outline-none"
              >
                {hexCells.length > 0 ? (
                  hexCells.map((h) => (
                    <option key={h.hexId} value={h.hexId}>
                      {h.hexId} ({h.centerLat.toFixed(4)},{" "}
                      {h.centerLon.toFixed(4)})
                    </option>
                  ))
                ) : (
                  <option value={CURITIBA_FALLBACK.hexId}>
                    HEX-0-0 (-25.4284, -49.2733)
                  </option>
                )}
              </select>
              <div className="mt-1.5 flex items-center gap-1.5 font-mono text-[10px] text-slate-400">
                <MapPin className="h-3 w-3 text-cyan-400" />
                <span>
                  Ofuscado: ({laplaceOffset.noisyLat.toFixed(5)},{" "}
                  {laplaceOffset.noisyLon.toFixed(5)}) · Δr=
                  {laplaceOffset.radiusMeters.toFixed(1)}m
                </span>
              </div>
            </div>
          </div>

          {/* Synthetic Presets & Noise Slider */}
          {sourceMode === "synthetic" && (
            <div className="rounded-lg border border-tactical-border bg-tactical-surface/60 p-3">
              <div className="flex flex-wrap items-center justify-between gap-2">
                <div className="flex flex-wrap gap-1.5">
                  {PRESETS.map((p) => (
                    <button
                      key={p.state}
                      type="button"
                      onClick={() => setPreset(p.state)}
                      className={`rounded-md border px-2.5 py-1 text-left transition ${
                        preset === p.state
                          ? "border-cyan-400 bg-cyan-500/20 text-cyan-100"
                          : "border-tactical-border bg-obsidian/70 text-slate-300 hover:border-slate-600"
                      }`}
                    >
                      <div className="text-xs font-semibold">{p.label}</div>
                      <div className="font-mono text-[10px] text-slate-400">
                        {p.subtitle}
                      </div>
                    </button>
                  ))}
                </div>

                <label className="flex items-center gap-2.5 text-xs text-slate-300">
                  <span className="font-mono text-[11px] text-slate-400">
                    Ruído Gaussiano: {noiseLevel.toFixed(2)}
                  </span>
                  <input
                    type="range"
                    min={0}
                    max={1.5}
                    step={0.05}
                    value={noiseLevel}
                    onChange={(e) => setNoiseLevel(Number(e.target.value))}
                    className="h-1.5 w-28 accent-cyan-400"
                  />
                </label>
              </div>
            </div>
          )}

          {/* Live 32-bin / 64-bar FFT Spectrum Canvas */}
          <div className="rounded-lg border border-tactical-border bg-obsidian p-2.5">
            <canvas
              ref={canvasRef}
              className="h-[188px] w-full rounded"
              aria-label="Espectro FFT 32 bins / 64 barras"
            />
          </div>

          {/* Extracted DSP Features + Client Classifier + Ephemeral Key */}
          <div className="grid gap-3 md:grid-cols-3">
            <div className="rounded-lg border border-tactical-border bg-tactical-surface/70 p-3">
              <div className="text-[10px] font-mono uppercase text-slate-400">
                Estado Classificado (Edge)
              </div>
              <div className="mt-1 text-sm font-semibold text-cyan-300">
                {kinematicStateLabel(classifiedState)}
              </div>
              <div className="mt-1 font-mono text-[10px] text-slate-400">
                Var: {magVariance.toFixed(3)} · Duty:{" "}
                {(features.microStepDutyCycle * 100).toFixed(0)}%
              </div>
            </div>

            <div className="rounded-lg border border-tactical-border bg-tactical-surface/70 p-3">
              <div className="text-[10px] font-mono uppercase text-slate-400">
                Energia Espectral (FFT)
              </div>
              <div className="mt-1 flex items-center gap-3 font-mono text-xs">
                <span className="text-cyan-300">
                  Passo: {features.stepBandEnergy.toFixed(3)}
                </span>
                <span className="text-amber-300">
                  Chassi: {features.chassisBandEnergy.toFixed(3)}
                </span>
              </div>
              <div className="mt-1 font-mono text-[10px] text-slate-400">
                Entropia Shannon: {features.spectralEntropy.toFixed(3)}
              </div>
            </div>

            <div className="rounded-lg border border-tactical-border bg-tactical-surface/70 p-3">
              <div className="flex items-center justify-between">
                <span className="text-[10px] font-mono uppercase text-slate-400">
                  Identidade P-256
                </span>
                <button
                  type="button"
                  onClick={() => {
                    submitEpochRef.current += 1;
                    setSecretKeyX(randomScalar());
                    setIngestResult(null);
                    setSubmitError(null);
                    setLastPacket(null);
                    setLastCanonical(null);
                  }}
                  className="flex items-center gap-1 font-mono text-[10px] text-cyan-400 hover:text-cyan-300"
                >
                  <KeyRound className="h-3 w-3" />
                  <span>Nova Chave</span>
                </button>
              </div>
              <div className="mt-1 truncate font-mono text-[11px] text-slate-200">
                Px: {publicKey.xHex.slice(0, 18)}…
              </div>
              <div className="mt-1 font-mono text-[10px] text-slate-400">
                Epoch Bucket: {getCurrentEpochBucket(60)}
              </div>
            </div>
          </div>

          {/* Actions */}
          <div className="flex flex-wrap items-center justify-between gap-2 pt-1">
            <div className="flex flex-wrap gap-2">
              <button
                type="button"
                disabled={submitting || !lastPacket}
                onClick={handleReplaySybil}
                className="flex items-center gap-1.5 rounded-md border border-amber-500/40 bg-amber-950/30 px-3 py-2 text-xs font-medium text-amber-200 transition hover:border-amber-400 disabled:cursor-not-allowed disabled:opacity-40"
              >
                <ShieldAlert className="h-3.5 w-3.5 text-amber-400" />
                <span>Simular Replay Sybil</span>
              </button>
              <button
                type="button"
                disabled={submitting}
                onClick={handleTamperProofTest}
                className="flex items-center gap-1.5 rounded-md border border-red-500/40 bg-red-950/30 px-3 py-2 text-xs font-medium text-red-200 transition hover:border-red-400 disabled:opacity-40"
              >
                <ShieldAlert className="h-3.5 w-3.5 text-red-400" />
                <span>Testar Adulteração</span>
              </button>
            </div>

            <button
              type="button"
              disabled={submitting}
              onClick={handleSignAndSend}
              className="flex items-center gap-2 rounded-md bg-cyan-500 px-4 py-2 text-xs font-semibold text-obsidian shadow-glow transition hover:bg-cyan-400 disabled:opacity-50"
            >
              <Send className="h-3.5 w-3.5" />
              <span>
                {submitting
                  ? "Assinando & Enviando..."
                  : "Assinar Prova P-256 & Enviar"}
              </span>
            </button>
          </div>

          {/* Server Verification Receipt */}
          {(ingestResult || submitError) && (
            <div
              className={`rounded-lg border p-3 font-mono text-xs ${
                !submitError && ingestResult?.accepted
                  ? "border-emerald-500/45 bg-emerald-950/25 text-emerald-200"
                  : "border-red-500/45 bg-red-950/25 text-red-200"
              }`}
            >
              <div className="flex items-center justify-between">
                <div className="flex items-center gap-2 font-semibold">
                  {!submitError && ingestResult?.accepted ? (
                    <>
                      <CheckCircle2 className="h-4 w-4 text-emerald-400" />
                      <span>PROVA SCHNORR P-256 ACEITA PELO SERVIDOR</span>
                    </>
                  ) : (
                    <>
                      <ShieldCheck className="h-4 w-4 text-red-400" />
                      <span>PACOTE REJEITADO PELO VERIFICADOR</span>
                    </>
                  )}
                </div>
                <span className="text-[10px] opacity-75">
                  POST {API_BASE_URL}/api/v1/telemetry/ingest
                </span>
              </div>

              {submitError ? (
                <div className="mt-1.5 text-[11px] text-red-300">
                  {submitError}
                </div>
              ) : (
                ingestResult && (
                  <div className="mt-2 space-y-1 text-[11px]">
                    <div>
                      <span className="text-slate-400">Motivo: </span>
                      <span>{ingestResult.reason}</span>
                    </div>
                    {ingestResult.nullifierHash && (
                      <div className="break-all">
                        <span className="text-slate-400">NullifierHash: </span>
                        <span className="text-cyan-300">
                          {ingestResult.nullifierHash}
                        </span>
                      </div>
                    )}
                    <div>
                      <span className="text-slate-400">
                        HMM Servidor:{" "}
                      </span>
                      <span>
                        {kinematicStateLabel(
                          ingestResult.serverClassifiedState
                        )}
                      </span>
                    </div>
                    {lastCanonical && (
                      <div className="truncate text-[10px] text-slate-400">
                        Payload: {lastCanonical}
                      </div>
                    )}
                  </div>
                )
              )}
            </div>
          )}
        </div>
      </div>
    </div>
  );
}
