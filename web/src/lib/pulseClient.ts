import * as signalR from "@microsoft/signalr";

export enum KinematicState {
  Idle = 0,
  Queueing = 1,
  Walking = 2,
  InTransit = 3,
}

export interface EcPointDto {
  xHex: string;
  yHex: string;
}

export interface SchnorrProofDto {
  publicKey: EcPointDto;
  commitmentR: EcPointDto;
  challengeHex: string;
  responseZHex: string;
  nullifierHash: string;
  epochBucket: number;
  nullifierPoint?: EcPointDto | null;
  commitmentR2?: EcPointDto | null;
}

export interface TelemetryPacketDto {
  hexId: string;
  targetPoiId: string | null;
  targetVehicleId: string | null;
  noisyLat: number;
  noisyLon: number;
  accelMagnitude64: number[];
  magVariance: number;
  rssiSamplesDbm: number[];
  clientClassifiedState: KinematicState;
  proof: SchnorrProofDto;
}

export interface GaitFeatures {
  stepBandEnergy: number;
  chassisBandEnergy: number;
  spectralEntropy: number;
  microStepDutyCycle: number;
  spectrum32: number[];
}

export interface QueueEstimate {
  queueLength: number;
  waitMinutes: number;
  waitP10: number;
  waitP90: number;
  serviceRatePerMin: number;
  confidence: number;
}

export interface PoiStateDto {
  id: string;
  name: string;
  category: string;
  hexId: string;
  lat: number;
  lon: number;
  serverCount: number;
  currentEstimate: QueueEstimate;
  rfDensity: number;
  forecastPlus5_10_15Min: number[];
}

export interface TransitVehicleStateDto {
  vehicleId: string;
  routeId: string;
  routeName: string;
  colorHex: string;
  lat: number;
  lon: number;
  bearing: number;
  occupancyPercent: number;
  estimatedPassengers: number;
  capacity: number;
  lastDwellSeconds: number;
}

export interface HexCellStateDto {
  hexId: string;
  centerLat: number;
  centerLon: number;
  boundaryLatLon: [number, number][];
  queuePressure: number;
  rfShadowDensity: number;
  transitDelayFactor: number;
  forecastPressure15m: number;
}

export interface CryptoAuditSnapshotDto {
  verifiedProofsCount: number;
  rejectedSybilCount: number;
  avgVerificationMs: number;
  epsilonBudget: number;
}

export interface CityBootstrapDto {
  hexCells: HexCellStateDto[];
  pois: PoiStateDto[];
  vehicles: TransitVehicleStateDto[];
  cryptoAudit: CryptoAuditSnapshotDto;
}

export interface ShockwaveRequestDto {
  hexId: string;
  scenarioType: string;
  intensity: number;
}

export interface PoiHistoryPointDto {
  timestampUtc: string;
  queueLength: number;
  waitMinutes: number;
  waitP10: number;
  waitP90: number;
  rfDensity: number;
}

export interface PoiHistoryResponseDto {
  poiId: string;
  history: PoiHistoryPointDto[];
}

export interface TelemetryIngestResponseDto {
  accepted: boolean;
  reason: string;
  nullifierHash: string | null;
  serverClassifiedState: KinematicState;
  features?: GaitFeatures | null;
}

export interface ShockwaveResponseDto {
  status: string;
  hexId: string;
  scenarioType: string;
  snapshot?: CityBootstrapDto;
}

export type HubConnectionStatus =
  | "connecting"
  | "connected"
  | "reconnecting"
  | "disconnected";

const RAW_API_URL = process.env.NEXT_PUBLIC_API_URL;
export const API_BASE_URL = (
  RAW_API_URL && RAW_API_URL.trim().length > 0
    ? RAW_API_URL.trim()
    : "http://localhost:5080"
).replace(/\/+$/, "");

async function parseJsonSafe<T>(res: Response): Promise<T | null> {
  const text = await res.text();
  if (!text) return null;
  try {
    return JSON.parse(text) as T;
  } catch {
    return null;
  }
}

export async function fetchBootstrap(
  signal?: AbortSignal
): Promise<CityBootstrapDto> {
  const res = await fetch(`${API_BASE_URL}/api/v1/city/bootstrap`, {
    method: "GET",
    cache: "no-store",
    signal,
  });
  if (!res.ok) {
    throw new Error(`Bootstrap request failed with HTTP ${res.status}`);
  }
  const data = await parseJsonSafe<CityBootstrapDto>(res);
  if (
    !data ||
    typeof data !== "object" ||
    !Array.isArray(data.hexCells) ||
    !Array.isArray(data.pois) ||
    !Array.isArray(data.vehicles) ||
    data.cryptoAudit === null ||
    typeof data.cryptoAudit !== "object"
  ) {
    throw new Error("Bootstrap response was empty or invalid.");
  }
  return data;
}

export async function fetchPoiHistory(
  poiId: string,
  signal?: AbortSignal
): Promise<PoiHistoryResponseDto> {
  const res = await fetch(
    `${API_BASE_URL}/api/v1/pois/${encodeURIComponent(poiId)}/history`,
    {
      method: "GET",
      cache: "no-store",
      signal,
    }
  );
  if (!res.ok) {
    throw new Error(`POI history failed with HTTP ${res.status}`);
  }
  const data = await parseJsonSafe<PoiHistoryResponseDto>(res);
  if (!data || !Array.isArray(data.history)) {
    throw new Error("POI history response was empty or invalid JSON");
  }
  return data;
}

export async function postTelemetry(
  packet: TelemetryPacketDto,
  signal?: AbortSignal
): Promise<TelemetryIngestResponseDto> {
  const res = await fetch(`${API_BASE_URL}/api/v1/telemetry/ingest`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(packet),
    signal,
  });

  const rawText = await res.text();
  let parsed: unknown = null;
  if (rawText) {
    try {
      parsed = JSON.parse(rawText);
    } catch {
      parsed = null;
    }
  }

  if (
    parsed &&
    typeof parsed === "object" &&
    typeof (parsed as Partial<TelemetryIngestResponseDto>).accepted === "boolean"
  ) {
    return parsed as TelemetryIngestResponseDto;
  }

  const errObj =
    parsed && typeof parsed === "object"
      ? (parsed as { error?: unknown; title?: unknown })
      : null;
  const errMessage =
    typeof errObj?.error === "string" && errObj.error.trim().length > 0
      ? errObj.error.trim()
      : typeof errObj?.title === "string" && errObj.title.trim().length > 0
        ? errObj.title.trim()
        : null;

  if (!res.ok) {
    throw new Error(errMessage || `Telemetry ingest failed with HTTP ${res.status}`);
  }

  throw new Error("Telemetry ingest response was empty or invalid JSON");
}

export async function postShockwave(
  req: ShockwaveRequestDto,
  signal?: AbortSignal
): Promise<ShockwaveResponseDto> {
  const res = await fetch(`${API_BASE_URL}/api/v1/simulation/shockwave`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(req),
    signal,
  });
  if (!res.ok) {
    const errText = await res.text();
    let extractedError: string | null = null;
    if (errText) {
      try {
        const parsed = JSON.parse(errText) as { error?: unknown; title?: unknown };
        if (typeof parsed?.error === "string" && parsed.error.trim().length > 0) {
          extractedError = parsed.error.trim();
        } else if (typeof parsed?.title === "string" && parsed.title.trim().length > 0) {
          extractedError = parsed.title.trim();
        }
      } catch {
        extractedError = null;
      }
    }
    const fallbackText = errText.trim().length > 0 ? errText.trim() : null;
    throw new Error(extractedError || fallbackText || `Shockwave failed with HTTP ${res.status}`);
  }
  const data = await parseJsonSafe<ShockwaveResponseDto>(res);
  if (
    !data ||
    typeof data !== "object" ||
    typeof data.status !== "string" ||
    data.status.trim().length === 0
  ) {
    throw new Error("Shockwave response was empty or invalid");
  }
  return data;
}

export function connectPulseHub(
  onUpdate: (snapshot: CityBootstrapDto) => void,
  onStatusChange: (status: HubConnectionStatus) => void
): () => void {
  let disposed = false;
  let retryTimer: ReturnType<typeof setTimeout> | null = null;

  const clearRetryTimer = () => {
    if (retryTimer !== null) {
      clearTimeout(retryTimer);
      retryTimer = null;
    }
  };

  const scheduleRetry = () => {
    if (disposed) return;
    clearRetryTimer();
    retryTimer = setTimeout(() => {
      retryTimer = null;
      void startConnection();
    }, 3000);
  };

  const connection = new signalR.HubConnectionBuilder()
    .withUrl(`${API_BASE_URL}/hubs/pulse`, { withCredentials: false })
    .withAutomaticReconnect([0, 1000, 2500, 5000, 10000])
    .configureLogging(signalR.LogLevel.Warning)
    .build();

  connection.on("ReceiveCityUpdate", (snapshot: CityBootstrapDto) => {
    if (!disposed && snapshot) {
      onUpdate(snapshot);
    }
  });

  connection.onreconnecting(() => {
    if (!disposed) onStatusChange("reconnecting");
  });

  connection.onreconnected(() => {
    clearRetryTimer();
    if (!disposed) onStatusChange("connected");
  });

  connection.onclose(() => {
    if (!disposed) {
      onStatusChange("disconnected");
      scheduleRetry();
    }
  });

  async function startConnection(): Promise<void> {
    if (disposed || connection.state !== signalR.HubConnectionState.Disconnected) {
      return;
    }
    onStatusChange("connecting");
    try {
      await connection.start();
      if (!disposed) {
        clearRetryTimer();
        onStatusChange("connected");
      }
    } catch {
      if (!disposed) {
        onStatusChange("disconnected");
        scheduleRetry();
      }
    }
  }

  void startConnection();

  return () => {
    disposed = true;
    clearRetryTimer();
    connection.off("ReceiveCityUpdate");
    void connection.stop().catch(() => undefined);
  };
}
