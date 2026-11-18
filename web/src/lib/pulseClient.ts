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

export const API_BASE_URL =
  process.env.NEXT_PUBLIC_API_URL ?? "http://localhost:5080";

async function parseJsonSafe<T>(res: Response): Promise<T | null> {
  const text = await res.text();
  if (!text) return null;
  try {
    return JSON.parse(text) as T;
  } catch {
    return null;
  }
}

export async function fetchBootstrap(): Promise<CityBootstrapDto> {
  const res = await fetch(`${API_BASE_URL}/api/v1/city/bootstrap`, {
    method: "GET",
    cache: "no-store",
  });
  if (!res.ok) {
    throw new Error(`Bootstrap request failed with HTTP ${res.status}`);
  }
  const data = await parseJsonSafe<CityBootstrapDto>(res);
  if (!data) {
    throw new Error("Bootstrap response was empty or invalid JSON");
  }
  return data;
}

export async function fetchPoiHistory(
  poiId: string
): Promise<PoiHistoryResponseDto> {
  const res = await fetch(
    `${API_BASE_URL}/api/v1/pois/${encodeURIComponent(poiId)}/history`,
    {
      method: "GET",
      cache: "no-store",
    }
  );
  if (!res.ok) {
    throw new Error(`POI history failed with HTTP ${res.status}`);
  }
  const data = await parseJsonSafe<PoiHistoryResponseDto>(res);
  return data ?? { poiId, history: [] };
}

export async function postTelemetry(
  packet: TelemetryPacketDto
): Promise<TelemetryIngestResponseDto> {
  const res = await fetch(`${API_BASE_URL}/api/v1/telemetry/ingest`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(packet),
  });
  const data = await parseJsonSafe<TelemetryIngestResponseDto>(res);
  if (data) {
    return data;
  }
  return {
    accepted: res.ok,
    reason: res.ok ? "Accepted" : `HTTP ${res.status}`,
    nullifierHash: packet.proof.nullifierHash,
    serverClassifiedState: packet.clientClassifiedState,
    features: null,
  };
}

export async function postShockwave(
  req: ShockwaveRequestDto
): Promise<ShockwaveResponseDto> {
  const res = await fetch(`${API_BASE_URL}/api/v1/simulation/shockwave`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(req),
  });
  if (!res.ok) {
    const errText = await res.text();
    throw new Error(errText || `Shockwave failed with HTTP ${res.status}`);
  }
  const data = await parseJsonSafe<ShockwaveResponseDto>(res);
  if (!data) {
    throw new Error("Shockwave response was empty");
  }
  return data;
}

export function connectPulseHub(
  onUpdate: (snapshot: CityBootstrapDto) => void,
  onStatusChange: (status: HubConnectionStatus) => void
): () => void {
  let disposed = false;
  let retryTimer: ReturnType<typeof setTimeout> | null = null;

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
    if (!disposed) onStatusChange("connected");
  });

  connection.onclose(() => {
    if (!disposed) {
      onStatusChange("disconnected");
      retryTimer = setTimeout(() => {
        void startConnection();
      }, 3000);
    }
  });

  async function startConnection(): Promise<void> {
    if (disposed) return;
    onStatusChange("connecting");
    try {
      await connection.start();
      if (!disposed) {
        onStatusChange("connected");
      }
    } catch {
      if (!disposed) {
        onStatusChange("disconnected");
        retryTimer = setTimeout(() => {
          void startConnection();
        }, 3000);
      }
    }
  }

  void startConnection();

  return () => {
    disposed = true;
    if (retryTimer !== null) {
      clearTimeout(retryTimer);
      retryTimer = null;
    }
    connection.off("ReceiveCityUpdate");
    void connection.stop().catch(() => undefined);
  };
}
