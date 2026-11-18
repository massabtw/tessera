import {
  EcPointDto,
  GaitFeatures,
  KinematicState,
  SchnorrProofDto,
} from "./pulseClient";

// Official FIPS 186-4 NIST P-256 (secp256r1) domain parameters
export const P256_P =
  0xffffffff00000001000000000000000000000000ffffffffffffffffffffffffn;
export const P256_A = P256_P - 3n;
export const P256_B =
  0x5ac635d8aa3a93e7b3ebbd55769886bc651d06b0cc53b0f63bce3c3e27d2604bn;
export const P256_GX =
  0x6b17d1f2e12c4247f8bce6e563a440f277037d812deb33a0f4a13945d898c296n;
export const P256_GY =
  0x4fe342e2fe1a7f9b8ee7eb4a7c0f9e162bce33576b315ececbb6406837bf51f5n;
export const P256_N =
  0xffffffff00000000ffffffffffffffffbce6faada7179e84f3b9cac2fc632551n;

export const DEFAULT_GEO_EPSILON = 0.025;
const SAMPLE_RATE_HZ = 16.0;
const FFT_SIZE = 64;
const EARTH_RADIUS_METERS = 6371000.0;

export interface AffinePoint {
  x: bigint;
  y: bigint;
  isInfinity: boolean;
}

const POINT_INFINITY: AffinePoint = { x: 0n, y: 0n, isInfinity: true };

function mod(a: bigint, m: bigint): bigint {
  const r = a % m;
  return r >= 0n ? r : r + m;
}

function modPow(base: bigint, exp: bigint, modulus: bigint): bigint {
  let result = 1n;
  let b = mod(base, modulus);
  let e = exp;
  while (e > 0n) {
    if ((e & 1n) === 1n) {
      result = (result * b) % modulus;
    }
    e >>= 1n;
    b = (b * b) % modulus;
  }
  return result;
}

function modInv(val: bigint, modulus: bigint): bigint {
  const v = mod(val, modulus);
  if (v === 0n) {
    throw new Error("Modular inverse does not exist for zero");
  }
  return modPow(v, modulus - 2n, modulus);
}

export function getGenerator(): AffinePoint {
  return { x: P256_GX, y: P256_GY, isInfinity: false };
}

export function isOnCurve(x: bigint, y: bigint): boolean {
  if (x < 0n || x >= P256_P || y < 0n || y >= P256_P) {
    return false;
  }
  const lhs = mod(y * y, P256_P);
  const rhs = mod(x * x * x + P256_A * x + P256_B, P256_P);
  return lhs === rhs;
}

export function pointAdd(p1: AffinePoint, p2: AffinePoint): AffinePoint {
  if (p1.isInfinity) return p2;
  if (p2.isInfinity) return p1;

  if (p1.x === p2.x) {
    if (mod(p1.y + p2.y, P256_P) === 0n) {
      return POINT_INFINITY;
    }
    const numerator = mod(3n * p1.x * p1.x + P256_A, P256_P);
    const denominator = mod(2n * p1.y, P256_P);
    const lambda = mod(numerator * modInv(denominator, P256_P), P256_P);
    const x3 = mod(lambda * lambda - 2n * p1.x, P256_P);
    const y3 = mod(lambda * (p1.x - x3) - p1.y, P256_P);
    return { x: x3, y: y3, isInfinity: false };
  }

  const numerator = mod(p2.y - p1.y, P256_P);
  const denominator = mod(p2.x - p1.x, P256_P);
  const lambda = mod(numerator * modInv(denominator, P256_P), P256_P);
  const x3 = mod(lambda * lambda - p1.x - p2.x, P256_P);
  const y3 = mod(lambda * (p1.x - x3) - p1.y, P256_P);
  return { x: x3, y: y3, isInfinity: false };
}

export function pointMultiply(point: AffinePoint, k: bigint): AffinePoint {
  let scalar = mod(k, P256_N);
  if (scalar === 0n || point.isInfinity) {
    return POINT_INFINITY;
  }

  let result = POINT_INFINITY;
  let addend = point;
  while (scalar > 0n) {
    if ((scalar & 1n) === 1n) {
      result = pointAdd(result, addend);
    }
    addend = pointAdd(addend, addend);
    scalar >>= 1n;
  }
  return result;
}

export function toHex64(value: bigint): string {
  const normalized = value < 0n ? mod(value, P256_P) : value;
  return normalized.toString(16).toLowerCase().padStart(64, "0");
}

export function fromHex(hex: string): bigint {
  const clean = hex.trim().replace(/^0x/i, "");
  if (!/^[0-9a-fA-F]{1,64}$/.test(clean)) {
    throw new Error("Invalid 256-bit hex scalar");
  }
  return BigInt("0x" + clean);
}

export function randomScalar(): bigint {
  const bytes = new Uint8Array(32);
  while (true) {
    crypto.getRandomValues(bytes);
    let hex = "";
    for (let i = 0; i < bytes.length; i++) {
      hex += bytes[i].toString(16).padStart(2, "0");
    }
    const candidate = BigInt("0x" + hex);
    if (candidate >= 1n && candidate < P256_N) {
      return candidate;
    }
  }
}

export function derivePublicKeyDto(secretKeyX: bigint): EcPointDto {
  const x = mod(secretKeyX, P256_N);
  const pt = pointMultiply(getGenerator(), x === 0n ? 1n : x);
  return {
    xHex: toHex64(pt.x),
    yHex: toHex64(pt.y),
  };
}

function sha256FallbackBytes(data: Uint8Array): string {
  const K = new Uint32Array([
    0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1,
    0x923f82a4, 0xab1c5ed5, 0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3,
    0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174, 0xe49b69c1, 0xefbe4786,
    0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da,
    0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147,
    0x06ca6351, 0x14292967, 0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13,
    0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85, 0xa2bfe8a1, 0xa81a664b,
    0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070,
    0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a,
    0x5b9cca4f, 0x682e6ff3, 0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208,
    0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2,
  ]);
  const rotr = (v: number, n: number) => (v >>> n) | (v << (32 - n));
  const paddedLen = Math.ceil((data.length + 9) / 64) * 64;
  const padded = new Uint8Array(paddedLen);
  padded.set(data);
  padded[data.length] = 0x80;
  const bitLen = data.length * 8;
  const view = new DataView(padded.buffer);
  view.setUint32(paddedLen - 8, Math.floor(bitLen / 0x100000000), false);
  view.setUint32(paddedLen - 4, bitLen >>> 0, false);

  let h0 = 0x6a09e667;
  let h1 = 0xbb67ae85;
  let h2 = 0x3c6ef372;
  let h3 = 0xa54ff53a;
  let h4 = 0x510e527f;
  let h5 = 0x9b05688c;
  let h6 = 0x1f83d9ab;
  let h7 = 0x5be0cd19;
  const w = new Uint32Array(64);

  for (let offset = 0; offset < paddedLen; offset += 64) {
    for (let i = 0; i < 16; i++) {
      w[i] = view.getUint32(offset + i * 4, false);
    }
    for (let i = 16; i < 64; i++) {
      const s0 = rotr(w[i - 15], 7) ^ rotr(w[i - 15], 18) ^ (w[i - 15] >>> 3);
      const s1 = rotr(w[i - 2], 17) ^ rotr(w[i - 2], 19) ^ (w[i - 2] >>> 10);
      w[i] = (w[i - 16] + s0 + w[i - 7] + s1) >>> 0;
    }
    let a = h0,
      b = h1,
      c = h2,
      d = h3,
      e = h4,
      f = h5,
      g = h6,
      h = h7;
    for (let i = 0; i < 64; i++) {
      const S1 = rotr(e, 6) ^ rotr(e, 11) ^ rotr(e, 25);
      const ch = (e & f) ^ (~e & g);
      const temp1 = (h + S1 + ch + K[i] + w[i]) >>> 0;
      const S0 = rotr(a, 2) ^ rotr(a, 13) ^ rotr(a, 22);
      const maj = (a & b) ^ (a & c) ^ (b & c);
      const temp2 = (S0 + maj) >>> 0;
      h = g;
      g = f;
      f = e;
      e = (d + temp1) >>> 0;
      d = c;
      c = b;
      b = a;
      a = (temp1 + temp2) >>> 0;
    }
    h0 = (h0 + a) >>> 0;
    h1 = (h1 + b) >>> 0;
    h2 = (h2 + c) >>> 0;
    h3 = (h3 + d) >>> 0;
    h4 = (h4 + e) >>> 0;
    h5 = (h5 + f) >>> 0;
    h6 = (h6 + g) >>> 0;
    h7 = (h7 + h) >>> 0;
  }

  return [h0, h1, h2, h3, h4, h5, h6, h7]
    .map((n) => n.toString(16).padStart(8, "0"))
    .join("");
}

export async function sha256Hex(text: string): Promise<string> {
  const bytes = new TextEncoder().encode(text);
  if (typeof globalThis.crypto !== "undefined" && globalThis.crypto.subtle) {
    const digest = await globalThis.crypto.subtle.digest("SHA-256", bytes);
    const arr = new Uint8Array(digest);
    let hex = "";
    for (let i = 0; i < arr.length; i++) {
      hex += arr[i].toString(16).padStart(2, "0");
    }
    return hex;
  }
  return sha256FallbackBytes(bytes);
}

export function getCurrentEpochBucket(bucketSeconds = 60): number {
  return Math.floor(Date.now() / (bucketSeconds * 1000));
}

export function buildCanonicalPayload(
  hexId: string,
  noisyLat: number,
  noisyLon: number,
  state: KinematicState,
  epochBucket: number
): string {
  return `${hexId}|${noisyLat.toFixed(6)}|${noisyLon.toFixed(6)}|${state}|${epochBucket}`;
}

export async function generateSchnorrProof(
  secretKeyX: bigint,
  payloadCanonical: string,
  hexId: string,
  epochBucket: number
): Promise<SchnorrProofDto> {
  let x = mod(secretKeyX, P256_N);
  if (x === 0n) {
    x = 1n;
  }
  const G = getGenerator();
  const P = pointMultiply(G, x);
  const xHex64 = toHex64(x);
  const pxHex64 = toHex64(P.x);
  const pyHex64 = toHex64(P.y);

  const nullifier = await sha256Hex(`${xHex64}|${epochBucket}|${hexId}`);

  while (true) {
    const k = randomScalar();
    const R = pointMultiply(G, k);
    if (R.isInfinity) continue;

    const rxHex64 = toHex64(R.x);
    const ryHex64 = toHex64(R.y);
    const challengeInput = `${rxHex64}|${ryHex64}|${pxHex64}|${pyHex64}|${nullifier}|${payloadCanonical}`;
    const challengeHashHex = await sha256Hex(challengeInput);
    const c = mod(BigInt("0x" + challengeHashHex), P256_N);
    if (c === 0n) continue;

    const z = mod(k + c * x, P256_N);
    if (z === 0n) continue;

    return {
      publicKey: { xHex: pxHex64, yHex: pyHex64 },
      commitmentR: { xHex: rxHex64, yHex: ryHex64 },
      challengeHex: toHex64(c),
      responseZHex: toHex64(z),
      nullifierHash: nullifier,
      epochBucket,
    };
  }
}

export async function verifySchnorrProofLocal(
  proof: SchnorrProofDto,
  payloadCanonical: string
): Promise<boolean> {
  try {
    if (!proof.nullifierHash || proof.nullifierHash.length !== 64) {
      return false;
    }
    const px = fromHex(proof.publicKey.xHex);
    const py = fromHex(proof.publicKey.yHex);
    const rx = fromHex(proof.commitmentR.xHex);
    const ry = fromHex(proof.commitmentR.yHex);
    const c = fromHex(proof.challengeHex);
    const z = fromHex(proof.responseZHex);

    if (!isOnCurve(px, py) || !isOnCurve(rx, ry)) return false;
    if (c <= 0n || c >= P256_N || z <= 0n || z >= P256_N) return false;

    const expectedHex = await sha256Hex(
      `${toHex64(rx)}|${toHex64(ry)}|${toHex64(px)}|${toHex64(py)}|${proof.nullifierHash}|${payloadCanonical}`
    );
    const expectedC = mod(BigInt("0x" + expectedHex), P256_N);
    if (c !== expectedC) return false;

    const lhs = pointMultiply(getGenerator(), z);
    const cP = pointMultiply({ x: px, y: py, isInfinity: false }, c);
    const rhs = pointAdd({ x: rx, y: ry, isInfinity: false }, cP);
    return !lhs.isInfinity && !rhs.isInfinity && lhs.x === rhs.x && lhs.y === rhs.y;
  } catch {
    return false;
  }
}

/**
 * Solves the negative branch W_{-1}(x) of the Lambert W function using
 * 8 iterations of Newton-Raphson for x in (-1/e, 0).
 */
export function solveLambertWMinus1(x: number): number {
  const negInvE = -1.0 / Math.E;
  if (x <= negInvE) {
    return -1.0;
  }
  if (x >= 0) {
    return -1.0;
  }

  let w: number;
  if (x > -0.25) {
    const l1 = Math.log(-x);
    const l2 = Math.log(-l1);
    w = l1 - l2 + l2 / l1;
  } else {
    const p = Math.sqrt(Math.max(0.0, 2.0 * (1.0 + Math.E * x)));
    w = -1.0 - p - (p * p) / 3.0;
  }

  if (w > -1.000001) {
    w = -1.000001;
  }

  for (let i = 0; i < 8; i++) {
    const ew = Math.exp(w);
    const f = w * ew - x;
    const fp = ew * (w + 1.0);
    if (Math.abs(fp) < 1e-18) break;
    const nextW = w - f / fp;
    w = nextW <= -1.000001 ? nextW : -1.000001;
  }
  return w;
}

export interface PlanarLaplaceResult {
  noisyLat: number;
  noisyLon: number;
  radiusMeters: number;
}

export function applyPlanarLaplace(
  lat: number,
  lon: number,
  epsilon = DEFAULT_GEO_EPSILON
): PlanarLaplaceResult {
  const theta = Math.random() * 2.0 * Math.PI;
  const u = 1e-12 + Math.random() * (1.0 - 2e-12);
  const x = (u - 1.0) / Math.E;
  const w = solveLambertWMinus1(x);
  const radiusMeters = Math.max(0.0, -(w + 1.0) / epsilon);

  const dLat =
    ((radiusMeters * Math.cos(theta)) / EARTH_RADIUS_METERS) *
    (180.0 / Math.PI);
  const cosLat = Math.cos((lat * Math.PI) / 180.0);
  const safeCosLat = Math.abs(cosLat) < 1e-6 ? 1e-6 : Math.abs(cosLat);
  const dLon =
    ((radiusMeters * Math.sin(theta)) / (EARTH_RADIUS_METERS * safeCosLat)) *
    (180.0 / Math.PI);

  return {
    noisyLat: Number((lat + dLat).toFixed(6)),
    noisyLon: Number((lon + dLon).toFixed(6)),
    radiusMeters,
  };
}

export function computeVariance(samples: number[]): number {
  if (!samples || samples.length === 0) return 0;
  let sum = 0;
  for (let i = 0; i < samples.length; i++) {
    sum += samples[i];
  }
  const mean = sum / samples.length;
  let sq = 0;
  for (let i = 0; i < samples.length; i++) {
    const d = samples[i] - mean;
    sq += d * d;
  }
  return sq / samples.length;
}

/**
 * 64-point in-place Cooley-Tukey Radix-2 FFT + gravity high-pass (0.90) + Hann window.
 * Matches backend SignalProcessing.Radix2Fft at 16 Hz sample rate (0.25 Hz bin spacing).
 */
export function extractGaitFeatures(
  accel64: number[],
  magVariance: number
): GaitFeatures {
  const m = new Float64Array(FFT_SIZE);
  const len = Math.min(FFT_SIZE, accel64?.length ?? 0);
  for (let i = 0; i < len; i++) {
    m[i] = Number.isFinite(accel64[i]) ? accel64[i] : 0;
  }

  // Gravity high-pass filter y[n] = 0.90 * (y[n-1] + m[n] - m[n-1])
  const y = new Float64Array(FFT_SIZE);
  y[0] = 0;
  for (let n = 1; n < FFT_SIZE; n++) {
    y[n] = 0.9 * (y[n - 1] + m[n] - m[n - 1]);
  }

  // Micro-step duty cycle across 8 sub-windows of 8 samples (matching backend Radix2Fft.cs)
  let microStepWindows = 0;
  for (let wIdx = 0; wIdx < 8; wIdx++) {
    let sqSum = 0;
    let peak = 0;
    const start = wIdx * 8;
    for (let s = 0; s < 8; s++) {
      const absVal = Math.abs(y[start + s]);
      sqSum += absVal * absVal;
      if (absVal > peak) {
        peak = absVal;
      }
    }
    const rms = Math.sqrt(sqSum / 8.0);
    if (rms > 0.12 && peak < 1.8) {
      microStepWindows++;
    }
  }
  let microStepDutyCycle = microStepWindows / 8.0;
  if (
    Number.isFinite(magVariance) &&
    magVariance > 0.03 &&
    magVariance < 0.65 &&
    microStepDutyCycle === 0.0
  ) {
    microStepDutyCycle = Math.min(0.375, Math.max(0.0, magVariance * 0.5));
  }

  // Hann windowing into complex buffer
  const real = new Float64Array(FFT_SIZE);
  const imag = new Float64Array(FFT_SIZE);
  for (let n = 0; n < FFT_SIZE; n++) {
    const w = 0.5 * (1.0 - Math.cos((2.0 * Math.PI * n) / (FFT_SIZE - 1)));
    real[n] = y[n] * w;
    imag[n] = 0;
  }

  // Bit-reversal permutation for N = 64 (6 bits)
  for (let i = 1, j = 0; i < FFT_SIZE; i++) {
    let bit = FFT_SIZE >> 1;
    while ((j & bit) !== 0) {
      j ^= bit;
      bit >>= 1;
    }
    j ^= bit;
    if (i < j) {
      const tr = real[i];
      real[i] = real[j];
      real[j] = tr;
      const ti = imag[i];
      imag[i] = imag[j];
      imag[j] = ti;
    }
  }

  // Cooley-Tukey butterfly stages
  for (let subLen = 2; subLen <= FFT_SIZE; subLen <<= 1) {
    const half = subLen >> 1;
    const ang = (-2.0 * Math.PI) / subLen;
    const wlenRe = Math.cos(ang);
    const wlenIm = Math.sin(ang);

    for (let i = 0; i < FFT_SIZE; i += subLen) {
      let wRe = 1.0;
      let wIm = 0.0;
      for (let j = 0; j < half; j++) {
        const idx1 = i + j;
        const idx2 = idx1 + half;
        const vRe = real[idx2] * wRe - imag[idx2] * wIm;
        const vIm = real[idx2] * wIm + imag[idx2] * wRe;

        real[idx2] = real[idx1] - vRe;
        imag[idx2] = imag[idx1] - vIm;
        real[idx1] += vRe;
        imag[idx1] += vIm;

        const nextWRe = wRe * wlenRe - wIm * wlenIm;
        wIm = wRe * wlenIm + wIm * wlenRe;
        wRe = nextWRe;
      }
    }
  }

  // 32 single-sided magnitude bins (df = 16 / 64 = 0.25 Hz)
  const spectrum32: number[] = new Array(32);
  const power32 = new Float64Array(32);
  for (let k = 0; k < 32; k++) {
    const magRaw = Math.hypot(real[k], imag[k]);
    const scale = k === 0 ? 1.0 / FFT_SIZE : 2.0 / FFT_SIZE;
    const mag = magRaw * scale;
    spectrum32[k] = mag;
    power32[k] = mag * mag;
  }

  // Step band: 0.5 - 2.25 Hz -> bins k = 2..9
  let stepBandEnergy = 0;
  for (let k = 2; k <= 9; k++) {
    stepBandEnergy += power32[k];
  }

  // Chassis band: 3.5 - 7.5 Hz -> bins k = 14..30
  let chassisBandEnergy = 0;
  for (let k = 14; k <= 30; k++) {
    chassisBandEnergy += power32[k];
  }

  // Normalized Shannon spectral entropy on positive frequency bins k = 1..31
  let totalPosPower = 0;
  for (let k = 1; k < 32; k++) {
    totalPosPower += power32[k];
  }
  let spectralEntropy = 0;
  if (totalPosPower > 1e-12) {
    let entropySum = 0;
    for (let k = 1; k < 32; k++) {
      const p = power32[k] / totalPosPower;
      if (p > 1e-15) {
        entropySum -= p * Math.log(p);
      }
    }
    spectralEntropy = Math.min(1, Math.max(0, entropySum / Math.log(31)));
  }

  return {
    stepBandEnergy,
    chassisBandEnergy,
    spectralEntropy,
    microStepDutyCycle,
    spectrum32,
  };
}

const HMM_EMISSION_MEANS: readonly number[][] = [
  [0.02, 0.02, 0.02, 0.55, 0.03], // Idle
  [0.18, 0.08, 0.45, 0.65, 0.22], // Queueing
  [1.15, 0.12, 0.55, 0.4, 1.05], // Walking
  [0.15, 1.05, 0.25, 0.55, 1.15], // InTransit
];

const HMM_EMISSION_SIGMAS: readonly number[][] = [
  [0.1, 0.1, 0.1, 0.6, 0.1], // Idle
  [0.16, 0.12, 0.22, 0.3, 0.2], // Queueing
  [0.5, 0.2, 0.5, 0.25, 0.55], // Walking
  [0.22, 0.45, 0.35, 0.3, 0.6], // InTransit
];

export function classifyKinematicState(
  features: GaitFeatures,
  magVariance: number
): KinematicState {
  const safeStep = Math.sqrt(
    Math.max(0, Number.isFinite(features.stepBandEnergy) ? features.stepBandEnergy : 0)
  );
  const safeChassis = Math.sqrt(
    Math.max(
      0,
      Number.isFinite(features.chassisBandEnergy) ? features.chassisBandEnergy : 0
    )
  );
  const safeDuty = Math.min(
    1,
    Math.max(
      0,
      Number.isFinite(features.microStepDutyCycle) ? features.microStepDutyCycle : 0
    )
  );
  const safeEntropy = Math.min(
    1,
    Math.max(
      0,
      Number.isFinite(features.spectralEntropy) ? features.spectralEntropy : 0.5
    )
  );
  const safeVar = Math.sqrt(
    Math.max(0, Number.isFinite(magVariance) ? magVariance : 0)
  );

  const obs = [safeStep, safeChassis, safeDuty, safeEntropy, safeVar];
  let bestState = KinematicState.Idle;
  let bestLogProb = -Infinity;

  for (let state = 0; state < 4; state++) {
    let logProb = 0;
    const means = HMM_EMISSION_MEANS[state];
    const sigmas = HMM_EMISSION_SIGMAS[state];
    for (let d = 0; d < 5; d++) {
      const z = (obs[d] - means[d]) / sigmas[d];
      logProb -= 0.5 * z * z + Math.log(sigmas[d]);
    }
    if (logProb > bestLogProb) {
      bestLogProb = logProb;
      bestState = state as KinematicState;
    }
  }

  return bestState;
}

function gaussianNoise(): number {
  const u1 = Math.max(1e-7, Math.random());
  const u2 = Math.random();
  return Math.sqrt(-2.0 * Math.log(u1)) * Math.cos(2.0 * Math.PI * u2);
}

export function generateSyntheticWaveform(
  preset: KinematicState,
  noiseLevel: number,
  phaseOffset = 0
): { accel64: number[]; rssiDbm: number[]; magVariance: number } {
  const accel64 = new Array<number>(FFT_SIZE);

  for (let n = 0; n < FFT_SIZE; n++) {
    const t = n / SAMPLE_RATE_HZ;
    const noise = gaussianNoise() * (0.03 + noiseLevel * 0.45);
    let val = 9.81;

    switch (preset) {
      case KinematicState.Idle: {
        val += noise * 0.35;
        break;
      }
      case KinematicState.Queueing: {
        const subWindow = Math.floor(n / 8);
        const isShuffling =
          subWindow === 1 || subWindow === 2 || subWindow === 5 || subWindow === 6;
        if (isShuffling) {
          val +=
            0.52 * Math.sin(2.0 * Math.PI * 1.05 * t + phaseOffset) +
            0.18 * Math.cos(2.0 * Math.PI * 2.1 * t);
        }
        val += noise * 0.7;
        break;
      }
      case KinematicState.Walking: {
        val +=
          1.85 * Math.sin(2.0 * Math.PI * 1.5 * t + phaseOffset) +
          0.45 * Math.sin(2.0 * Math.PI * 3.0 * t + phaseOffset * 0.5) +
          noise;
        break;
      }
      case KinematicState.InTransit: {
        val +=
          1.45 * Math.sin(2.0 * Math.PI * 5.25 * t + phaseOffset) +
          0.65 * Math.sin(2.0 * Math.PI * 4.0 * t + phaseOffset * 0.7) +
          0.35 * Math.sin(2.0 * Math.PI * 6.5 * t) +
          noise;
        break;
      }
    }
    accel64[n] = Number(val.toFixed(4));
  }

  const baseRssi =
    preset === KinematicState.Idle
      ? -62
      : preset === KinematicState.Queueing
        ? -75
        : preset === KinematicState.Walking
          ? -69
          : -78;
  const rssiSpread =
    preset === KinematicState.Idle
      ? 1.8
      : preset === KinematicState.Queueing
        ? 5.8
        : preset === KinematicState.Walking
          ? 3.4
          : 6.8;

  const rssiDbm = Array.from({ length: 12 }, () =>
    Number((baseRssi + gaussianNoise() * rssiSpread).toFixed(2))
  );

  const magVariance = computeVariance(accel64);
  return { accel64, rssiDbm, magVariance };
}

export function kinematicStateLabel(state: KinematicState): string {
  switch (state) {
    case KinematicState.Idle:
      return "Ocioso (Idle)";
    case KinematicState.Queueing:
      return "Em Fila (Queueing)";
    case KinematicState.Walking:
      return "Caminhada (Walking)";
    case KinematicState.InTransit:
      return "Biarticulado (InTransit)";
  }
}

export { SAMPLE_RATE_HZ };
