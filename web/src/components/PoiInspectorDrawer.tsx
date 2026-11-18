"use client";

import React, { useEffect, useMemo, useRef, useState } from "react";
import {
  Activity,
  AlertTriangle,
  Ambulance,
  Bus,
  CloudLightning,
  Gauge,
  Radio,
  Users,
  X,
} from "lucide-react";
import {
  CityBootstrapDto,
  HexCellStateDto,
  PoiHistoryPointDto,
  PoiStateDto,
  fetchPoiHistory,
  postShockwave,
} from "@/lib/pulseClient";

interface PoiInspectorDrawerProps {
  poi: PoiStateDto | null;
  hexCell: HexCellStateDto | null;
  onClose: () => void;
  onShockwaveApplied?: (snapshot: CityBootstrapDto) => void;
}

interface FanChartPoint {
  label: string;
  wait: number;
  p10: number;
  p90: number;
  isForecast: boolean;
}

interface ShockwaveButtonConfig {
  label: string;
  scenarioType: string;
  intensity: number;
  description: string;
  accentClass: string;
  icon: React.ReactNode;
}

const SHOCKWAVES: ShockwaveButtonConfig[] = [
  {
    label: "Tempestade Súbita",
    scenarioType: "Storm",
    intensity: 0.85,
    description: "Queda de velocidade viária e aumento de abrigos",
    accentClass:
      "border-cyan-500/40 bg-cyan-950/30 hover:border-cyan-400 hover:bg-cyan-900/40 text-cyan-200",
    icon: <CloudLightning className="h-4 w-4 text-cyan-400" />,
  },
  {
    label: "Falha no Biarticulado",
    scenarioType: "BusFailure",
    intensity: 0.9,
    description: "Retenção em estação-tubo e acúmulo no corredor",
    accentClass:
      "border-amber-500/40 bg-amber-950/30 hover:border-amber-400 hover:bg-amber-900/40 text-amber-200",
    icon: <Bus className="h-4 w-4 text-amber-400" />,
  },
  {
    label: "Pico Hospitalar",
    scenarioType: "HospitalSurge",
    intensity: 0.95,
    description: "Sobrecarga súbita de triagem e espera médica",
    accentClass:
      "border-red-500/40 bg-red-950/30 hover:border-red-400 hover:bg-red-900/40 text-red-200",
    icon: <Ambulance className="h-4 w-4 text-red-400" />,
  },
];

export default function PoiInspectorDrawer({
  poi,
  hexCell,
  onClose,
  onShockwaveApplied,
}: PoiInspectorDrawerProps) {
  const [history, setHistory] = useState<PoiHistoryPointDto[]>([]);
  const [loadingHistory, setLoadingHistory] = useState(false);
  const [historyError, setHistoryError] = useState<string | null>(null);
  const [activeHoverIdx, setActiveHoverIdx] = useState<number | null>(null);
  const [shockwaveBusy, setShockwaveBusy] = useState<string | null>(null);
  const [shockwaveFeedback, setShockwaveFeedback] = useState<{
    ok: boolean;
    message: string;
  } | null>(null);

  const poiId = poi?.id ?? null;
  const activePoiIdRef = useRef<string | null>(poiId);
  const mountedRef = useRef<boolean>(true);
  const shockwaveBusyRef = useRef<boolean>(false);

  activePoiIdRef.current = poiId;

  useEffect(() => {
    mountedRef.current = true;
    return () => {
      mountedRef.current = false;
    };
  }, []);

  useEffect(() => {
    setShockwaveFeedback(null);
    setActiveHoverIdx(null);
    setHistoryError(null);

    if (!poiId) {
      setHistory([]);
      setLoadingHistory(false);
      return;
    }

    const controller = new AbortController();
    setLoadingHistory(true);
    fetchPoiHistory(poiId, controller.signal)
      .then((res) => {
        if (!controller.signal.aborted) {
          setHistory(res.history ?? []);
          setHistoryError(null);
        }
      })
      .catch((err) => {
        if (
          controller.signal.aborted ||
          (err instanceof DOMException && err.name === "AbortError")
        ) {
          return;
        }
        setHistory([]);
        setHistoryError(
          err instanceof Error ? err.message : "Falha ao carregar histórico."
        );
      })
      .finally(() => {
        if (!controller.signal.aborted) {
          setLoadingHistory(false);
        }
      });

    return () => {
      controller.abort();
    };
  }, [poiId]);

  const chartPoints = useMemo<FanChartPoint[]>(() => {
    if (!poi) return [];

    const safeNonNeg = (v: unknown): number =>
      typeof v === "number" && Number.isFinite(v) ? Math.max(0, v) : 0;

    const est = poi.currentEstimate;
    const estWait = safeNonNeg(est?.waitMinutes);
    const estP10 = safeNonNeg(est?.waitP10);
    const estP90 = Math.max(estWait, safeNonNeg(est?.waitP90));
    const estConf =
      typeof est?.confidence === "number" && Number.isFinite(est.confidence)
        ? Math.min(1, Math.max(0, est.confidence))
        : 0.5;

    const recentHist = history.slice(-3);
    const pts: FanChartPoint[] = recentHist.map((h, i) => {
      const hw = safeNonNeg(h.waitMinutes);
      return {
        label: `-${(recentHist.length - i) * 1}m`,
        wait: hw,
        p10: safeNonNeg(h.waitP10),
        p90: Math.max(hw, safeNonNeg(h.waitP90)),
        isForecast: false,
      };
    });

    pts.push({
      label: "Agora",
      wait: estWait,
      p10: estP10,
      p90: estP90,
      isForecast: false,
    });

    const baseHalfSpread = Math.max(
      1.0,
      (estP90 - estP10) * 0.5,
      estWait * (0.22 + (1 - estConf) * 0.25)
    );

    const f5 = safeNonNeg(poi.forecastPlus5_10_15Min?.[0] ?? estWait);
    const f10 = safeNonNeg(poi.forecastPlus5_10_15Min?.[1] ?? f5);
    const f15 = safeNonNeg(poi.forecastPlus5_10_15Min?.[2] ?? f10);
    const forecasts = [
      { label: "+5m", val: f5, mult: 1.25 },
      { label: "+10m", val: f10, mult: 1.65 },
      { label: "+15m", val: f15, mult: 2.05 },
    ];

    for (const f of forecasts) {
      const w = safeNonNeg(f.val);
      const half = baseHalfSpread * f.mult;
      pts.push({
        label: f.label,
        wait: w,
        p10: Math.max(0, w - half * 0.75),
        p90: w + half,
        isForecast: true,
      });
    }

    return pts;
  }, [poi, history]);

  if (!poi) return null;

  const est = poi.currentEstimate;
  const finiteMax = Math.max(
    12,
    ...chartPoints.map((p) => (Number.isFinite(p.p90) ? p.p90 * 1.15 : 0)),
    ...chartPoints.map((p) => (Number.isFinite(p.wait) ? p.wait * 1.2 : 0))
  );
  const maxVal = Number.isFinite(finiteMax) && finiteMax > 0 ? finiteMax : 12;

  // SVG Fan Chart geometry
  const svgW = 360;
  const svgH = 164;
  const padL = 32;
  const padR = 14;
  const padT = 14;
  const padB = 26;
  const plotW = svgW - padL - padR;
  const plotH = svgH - padT - padB;

  const xAt = (idx: number) =>
    chartPoints.length <= 1
      ? padL
      : padL + (idx / (chartPoints.length - 1)) * plotW;
  const yAt = (val: number) =>
    padT + plotH - Math.min(1, Math.max(0, val / maxVal)) * plotH;

  const medianPath = chartPoints
    .map((p, i) => `${i === 0 ? "M" : "L"}${xAt(i).toFixed(1)},${yAt(p.wait).toFixed(1)}`)
    .join(" ");

  const p90Path = chartPoints
    .map((p, i) => `${i === 0 ? "M" : "L"}${xAt(i).toFixed(1)},${yAt(p.p90).toFixed(1)}`)
    .join(" ");

  const p10Path = chartPoints
    .map((p, i) => `${i === 0 ? "M" : "L"}${xAt(i).toFixed(1)},${yAt(p.p10).toFixed(1)}`)
    .join(" ");

  const bandPolygon =
    chartPoints.length > 1
      ? [
          ...chartPoints.map((p, i) => `${xAt(i).toFixed(1)},${yAt(p.p90).toFixed(1)}`),
          ...[...chartPoints]
            .reverse()
            .map(
              (p, i) =>
                `${xAt(chartPoints.length - 1 - i).toFixed(1)},${yAt(p.p10).toFixed(1)}`
            ),
        ].join(" ")
      : "";

  const nowIndex = chartPoints.findIndex((p) => p.label === "Agora");
  const activePoint =
    activeHoverIdx !== null && activeHoverIdx < chartPoints.length
      ? chartPoints[activeHoverIdx]
      : chartPoints[chartPoints.length - 1];

  const handleShockwave = async (cfg: ShockwaveButtonConfig) => {
    if (!poi || shockwaveBusyRef.current) return;
    const targetPoiId = poi.id;
    const targetHexId = poi.hexId;
    shockwaveBusyRef.current = true;
    setShockwaveBusy(cfg.scenarioType);
    setShockwaveFeedback(null);
    try {
      const res = await postShockwave({
        hexId: targetHexId,
        scenarioType: cfg.scenarioType,
        intensity: cfg.intensity,
      });
      if (!mountedRef.current) return;
      if (res.snapshot && onShockwaveApplied) {
        onShockwaveApplied(res.snapshot);
      }
      if (activePoiIdRef.current === targetPoiId) {
        setShockwaveFeedback({
          ok: true,
          message: `Onda de choque "${cfg.label}" aplicada em ${targetHexId}`,
        });
      }
    } catch (err) {
      if (!mountedRef.current) return;
      if (activePoiIdRef.current === targetPoiId) {
        setShockwaveFeedback({
          ok: false,
          message:
            err instanceof Error
              ? err.message
              : "Falha ao aplicar onda de choque.",
        });
      }
    } finally {
      shockwaveBusyRef.current = false;
      if (mountedRef.current) {
        setShockwaveBusy(null);
      }
    }
  };

  return (
    <aside className="fixed right-0 top-14 bottom-10 z-30 flex w-full max-w-[420px] flex-col border-l border-tactical-border bg-tactical-panel/95 shadow-2xl backdrop-blur-xl">
      {/* Header */}
      <div className="flex items-start justify-between border-b border-tactical-border px-4 py-3.5">
        <div className="min-w-0 pr-3">
          <div className="flex items-center gap-2">
            <span className="rounded bg-cyan-500/15 px-1.5 py-0.5 font-mono text-[10px] font-semibold uppercase tracking-wider text-cyan-300 border border-cyan-500/30">
              {poi.category}
            </span>
            <span className="font-mono text-[11px] text-slate-400">
              {poi.hexId}
            </span>
          </div>
          <h2 className="mt-1 truncate text-base font-semibold text-slate-100">
            {poi.name}
          </h2>
          <p className="font-mono text-[10px] text-slate-400">
            {poi.lat.toFixed(5)}, {poi.lon.toFixed(5)} · {poi.serverCount}{" "}
            {poi.serverCount === 1 ? "guichê ativo" : "guichês ativos"}
          </p>
        </div>
        <button
          type="button"
          onClick={onClose}
          aria-label="Fechar inspetor"
          className="rounded-md border border-tactical-border bg-tactical-surface p-1.5 text-slate-400 transition hover:border-slate-500 hover:text-slate-100"
        >
          <X className="h-4 w-4" />
        </button>
      </div>

      {/* Scrollable Body */}
      <div className="flex-1 space-y-4 overflow-y-auto px-4 py-4">
        {/* Primary KPI Grid */}
        <div className="grid grid-cols-2 gap-2.5">
          <div className="rounded-lg border border-tactical-border bg-tactical-surface/80 p-3">
            <div className="flex items-center justify-between text-[11px] text-slate-400">
              <span>Espera Estimada</span>
              <Activity className="h-3.5 w-3.5 text-cyan-400" />
            </div>
            <div className="mt-1 flex items-baseline gap-1.5 font-mono">
              <span className="text-2xl font-bold tabular-nums text-slate-50">
                {est.waitMinutes.toFixed(1)}
              </span>
              <span className="text-xs text-slate-400">min</span>
            </div>
            <div className="mt-1 font-mono text-[10px] text-cyan-300/90">
              P10–P90: {est.waitP10.toFixed(1)}–{est.waitP90.toFixed(1)}m
            </div>
          </div>

          <div className="rounded-lg border border-tactical-border bg-tactical-surface/80 p-3">
            <div className="flex items-center justify-between text-[11px] text-slate-400">
              <span>Comprimento da Fila</span>
              <Users className="h-3.5 w-3.5 text-amber-400" />
            </div>
            <div className="mt-1 flex items-baseline gap-1.5 font-mono">
              <span className="text-2xl font-bold tabular-nums text-slate-50">
                {est.queueLength.toFixed(1)}
              </span>
              <span className="text-xs text-slate-400">pessoas</span>
            </div>
            <div className="mt-1 font-mono text-[10px] text-slate-400">
              Confiança PF: {(est.confidence * 100).toFixed(0)}%
            </div>
          </div>

          <div className="rounded-lg border border-tactical-border bg-tactical-surface/80 p-3">
            <div className="flex items-center justify-between text-[11px] text-slate-400">
              <span>Taxa de Serviço (μₜ)</span>
              <Gauge className="h-3.5 w-3.5 text-emerald-400" />
            </div>
            <div className="mt-1 flex items-baseline gap-1.5 font-mono">
              <span className="text-lg font-bold tabular-nums text-emerald-300">
                {est.serviceRatePerMin.toFixed(2)}
              </span>
              <span className="text-[11px] text-slate-400">atend/min</span>
            </div>
            <div className="mt-0.5 font-mono text-[10px] text-slate-400">
              Mₜ/Mₜ/{poi.serverCount} Erlang
            </div>
          </div>

          <div className="rounded-lg border border-tactical-border bg-tactical-surface/80 p-3">
            <div className="flex items-center justify-between text-[11px] text-slate-400">
              <span>Sombra RF (Multipath)</span>
              <Radio className="h-3.5 w-3.5 text-amber-400" />
            </div>
            <div className="mt-1 flex items-baseline gap-1.5 font-mono">
              <span className="text-lg font-bold tabular-nums text-amber-300">
                {(poi.rfDensity * 100).toFixed(0)}%
              </span>
              <span className="text-[11px] text-slate-400">densidade</span>
            </div>
            <div className="mt-0.5 font-mono text-[10px] text-slate-400">
              {hexCell
                ? `Atraso hex: ${hexCell.transitDelayFactor.toFixed(2)}x`
                : "Sinal RSSI agregado"}
            </div>
          </div>
        </div>

        {/* Interactive SVG Fan Chart (+5, +10, +15 min) */}
        <div className="rounded-lg border border-tactical-border bg-tactical-surface/70 p-3">
          <div className="flex items-center justify-between">
            <div>
              <h3 className="text-xs font-semibold uppercase tracking-wider text-slate-200">
                Previsão Espaço-Temporal (Fan Chart)
              </h3>
              <p className="text-[11px] text-slate-400">
                Horizonte +5 / +10 / +15 min com banda P10–P90
              </p>
            </div>
            {loadingHistory && (
              <span className="font-mono text-[10px] text-cyan-400">
                sync...
              </span>
            )}
            {!loadingHistory && historyError && (
              <span
                className="font-mono text-[10px] text-amber-400"
                title={historyError}
              >
                histórico indisponível
              </span>
            )}
          </div>

          {activePoint && (
            <div className="mt-2 flex items-center justify-between rounded border border-tactical-border/70 bg-obsidian/70 px-2.5 py-1 font-mono text-[11px]">
              <span className="text-slate-300">
                Horizonte:{" "}
                <strong className="text-cyan-300">{activePoint.label}</strong>
              </span>
              <span className="text-slate-200">
                {activePoint.wait.toFixed(1)}m{" "}
                <span className="text-slate-400">
                  [{activePoint.p10.toFixed(1)}–{activePoint.p90.toFixed(1)}]
                </span>
              </span>
            </div>
          )}

          <div className="mt-2">
            <svg
              viewBox={`0 0 ${svgW} ${svgH}`}
              className="w-full select-none overflow-visible"
              role="img"
              aria-label="Previsão de fila P10-P90"
            >
              <defs>
                <linearGradient id="fanBandGrad" x1="0" y1="0" x2="0" y2="1">
                  <stop offset="0%" stopColor="#06B6D4" stopOpacity="0.34" />
                  <stop offset="100%" stopColor="#06B6D4" stopOpacity="0.06" />
                </linearGradient>
              </defs>

              {/* Horizontal grid lines */}
              {[0, 0.25, 0.5, 0.75, 1].map((frac) => {
                const y = padT + plotH * (1 - frac);
                const labelVal = (maxVal * frac).toFixed(0);
                return (
                  <g key={frac}>
                    <line
                      x1={padL}
                      y1={y}
                      x2={svgW - padR}
                      y2={y}
                      stroke="#1F2A3D"
                      strokeDasharray={frac === 0 ? undefined : "3 3"}
                    />
                    <text
                      x={padL - 5}
                      y={y + 3}
                      textAnchor="end"
                      className="fill-slate-500 font-mono text-[9px]"
                    >
                      {labelVal}m
                    </text>
                  </g>
                );
              })}

              {/* Vertical divider at T=Now */}
              {nowIndex >= 0 && (
                <line
                  x1={xAt(nowIndex)}
                  y1={padT}
                  x2={xAt(nowIndex)}
                  y2={padT + plotH}
                  stroke="#334155"
                  strokeDasharray="2 2"
                />
              )}

              {/* P10-P90 Shaded Confidence Band */}
              {bandPolygon && (
                <polygon points={bandPolygon} fill="url(#fanBandGrad)" />
              )}

              {/* P10 & P90 Bounds */}
              {p90Path && (
                <path
                  d={p90Path}
                  fill="none"
                  stroke="#22D3EE"
                  strokeOpacity={0.4}
                  strokeWidth={1}
                  strokeDasharray="3 3"
                />
              )}
              {p10Path && (
                <path
                  d={p10Path}
                  fill="none"
                  stroke="#22D3EE"
                  strokeOpacity={0.4}
                  strokeWidth={1}
                  strokeDasharray="3 3"
                />
              )}

              {/* Main Forecast Line */}
              {medianPath && (
                <path
                  d={medianPath}
                  fill="none"
                  stroke="#06B6D4"
                  strokeWidth={2.25}
                  strokeLinecap="round"
                  strokeLinejoin="round"
                />
              )}

              {/* Interactive Data Points + X Labels */}
              {chartPoints.map((pt, idx) => {
                const cx = xAt(idx);
                const cy = yAt(pt.wait);
                const isHovered = activeHoverIdx === idx;
                return (
                  <g
                    key={`${pt.label}-${idx}`}
                    className="cursor-pointer"
                    onMouseEnter={() => setActiveHoverIdx(idx)}
                    onMouseLeave={() => setActiveHoverIdx(null)}
                  >
                    <circle cx={cx} cy={cy} r={12} fill="transparent" />
                    <circle
                      cx={cx}
                      cy={cy}
                      r={isHovered ? 4.8 : pt.isForecast ? 3.5 : 3}
                      fill={pt.isForecast ? "#F59E0B" : "#06B6D4"}
                      stroke="#090B10"
                      strokeWidth={1.5}
                    />
                    <text
                      x={cx}
                      y={svgH - 6}
                      textAnchor="middle"
                      className={`font-mono text-[9px] ${
                        pt.isForecast ? "fill-amber-300" : "fill-slate-400"
                      }`}
                    >
                      {pt.label}
                    </text>
                  </g>
                );
              })}
            </svg>
          </div>
        </div>

        {/* Urban Shockwave Controls */}
        <div className="rounded-lg border border-tactical-border bg-tactical-surface/70 p-3">
          <div className="flex items-center gap-2">
            <AlertTriangle className="h-4 w-4 text-amber-400" />
            <h3 className="text-xs font-semibold uppercase tracking-wider text-slate-200">
              Injetar Onda de Choque Urbana
            </h3>
          </div>
          <p className="mt-0.5 text-[11px] text-slate-400">
            Dispara perturbação no grafo GNN/Laplaciano em{" "}
            <span className="font-mono text-cyan-300">{poi.hexId}</span> e
            vizinhos.
          </p>

          <div className="mt-3 space-y-2">
            {SHOCKWAVES.map((cfg) => {
              const busy = shockwaveBusy === cfg.scenarioType;
              return (
                <button
                  key={cfg.scenarioType}
                  type="button"
                  disabled={shockwaveBusy !== null}
                  onClick={() => handleShockwave(cfg)}
                  className={`flex w-full items-center justify-between rounded-md border px-3 py-2 text-left transition disabled:opacity-50 ${cfg.accentClass}`}
                >
                  <div className="flex items-center gap-2.5">
                    {cfg.icon}
                    <div>
                      <div className="text-xs font-semibold">{cfg.label}</div>
                      <div className="text-[10px] text-slate-400">
                        {cfg.description}
                      </div>
                    </div>
                  </div>
                  <span className="font-mono text-[10px] uppercase tracking-wider opacity-80">
                    {busy ? "Aplicando..." : `${(cfg.intensity * 100).toFixed(0)}%`}
                  </span>
                </button>
              );
            })}
          </div>

          {shockwaveFeedback && (
            <div
              className={`mt-2.5 rounded border px-2.5 py-1.5 font-mono text-[11px] ${
                shockwaveFeedback.ok
                  ? "border-emerald-500/40 bg-emerald-950/30 text-emerald-300"
                  : "border-red-500/40 bg-red-950/30 text-red-300"
              }`}
            >
              {shockwaveFeedback.message}
            </div>
          )}
        </div>
      </div>
    </aside>
  );
}
