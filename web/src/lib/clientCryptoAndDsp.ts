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
export const MIN_GEO_EPSILON = 1e-9;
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
  if (value < 0n || value >= 1n << 256n) {
    throw new RangeError("Value must be non-negative and fit within 256 bits.");
  }
  return value.toString(16).toLowerCase().padStart(64, "0");
}

export function isCanonicalHex64(hex: string | null | undefined): hex is string {
  return typeof hex === "string" && /^[0-9a-f]{64}$/.test(hex);
}

export function fromCanonicalHex64(hex: string | null | undefined): bigint {
  if (!isCanonicalHex64(hex)) {
    throw new Error("Invalid canonical 64-char lowercase hex string");
  }
  return BigInt("0x" + hex);
}

export function fromHex(hex: string): bigint {
  const clean = hex.trim().replace(/^0x/i, "");
  if (!/^[0-9a-fA-F]{1,64}$/.test(clean)) {
    throw new Error("Invalid 256-bit hex scalar");
  }
  return BigInt("0x" + clean);
}

function cryptoUniform(): number {
  const buf = new Uint32Array(2);
  globalThis.crypto.getRandomValues(buf);
  const hi = buf[0] >>> 5; // 27 bits
  const lo = buf[1] >>> 6; // 26 bits
  return (hi * 67108864 + lo) / 9007199254740992;
}

export function randomScalar(): bigint {
  const bytes = new Uint8Array(32);
  while (true) {
    globalThis.crypto.getRandomValues(bytes);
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
  if (secretKeyX <= 0n || secretKeyX >= P256_N) {
    throw new RangeError("Secret key x must be strictly within [1, N - 1].");
  }
  const pt = pointMultiply(getGenerator(), secretKeyX);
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

export const NULLIFIER_GENERATOR_DOMAIN_TAG = "TESSERA-NULLIFIER-GEN-V1";
export const NULLIFIER_HASH_DOMAIN_TAG = "TESSERA-NULLIFIER-V1";
export const DLEQ_CHALLENGE_DOMAIN_TAG = "TESSERA-DLEQ-P256-V1";
export const PAYLOAD_PREFIX = "TESSERA-V2";
const P256_SQRT_EXP = (P256_P + 1n) >> 2n;
const HEX_ID_REGEX = /^HEX--?\d+--?\d+$/;

function sha256SyncHex(text: string): string {
  return sha256FallbackBytes(new TextEncoder().encode(text));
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

export async function hashToP256(
  domainTag: string,
  epochBucket: number,
  hexId: string
): Promise<AffinePoint> {
  if (!domainTag || !hexId) {
    throw new Error("domainTag and hexId are required for hashToP256.");
  }
  if (!Number.isSafeInteger(epochBucket)) {
    throw new RangeError("epochBucket must be a safe integer.");
  }

  for (let counter = 0; counter < 4096; counter++) {
    const hashHex = await sha256Hex(
      `${domainTag}|${epochBucket}|${hexId}|${counter}`
    );
    const x = BigInt("0x" + hashHex);
    if (x >= P256_P) continue;

    const rhs = mod(x * x * x + P256_A * x + P256_B, P256_P);
    let y = modPow(rhs, P256_SQRT_EXP, P256_P);
    if (mod(y * y, P256_P) !== rhs) continue;

    if ((y & 1n) !== 0n) {
      y = P256_P - y;
    }

    if (isOnCurve(x, y)) {
      return { x, y, isInfinity: false };
    }
  }

  throw new Error("Failed to hash input onto NIST P-256 curve.");
}

export function getCurrentEpochBucket(bucketSeconds = 60): number {
  return Math.floor(Date.now() / (bucketSeconds * 1000));
}

const F64_BUF = new ArrayBuffer(8);
const F64_VIEW = new DataView(F64_BUF);

function formatFixed(
  value: number,
  decimals: number,
  scale: number,
  scaleInt: bigint
): string {
  if (!Number.isFinite(value)) {
    return decimals === 4 ? "0.0000" : "0.000000";
  }

  const abs = Math.abs(value);
  if (abs > 1e11) {
    F64_VIEW.setFloat64(0, value, false);
    const bits = F64_VIEW.getBigUint64(0, false);
    return "f64:" + bits.toString(16).padStart(16, "0");
  }

  const q = BigInt(Math.floor(abs * scale + 0.5));
  if (q === 0n) {
    return decimals === 4 ? "0.0000" : "0.000000";
  }

  const sign = value < 0 ? "-" : "";
  const intPart = q / scaleInt;
  const fracPart = q % scaleInt;
  return `${sign}${intPart.toString()}.${fracPart.toString().padStart(decimals, "0")}`;
}

export function formatFixed6(value: number): string {
  return formatFixed(value, 6, 1_000_000.0, 1_000_000n);
}

export function formatFixed4(value: number): string {
  return formatFixed(value, 4, 10_000.0, 10_000n);
}

function computeSampleDigest4(samples?: number[] | null): string {
  if (!samples || samples.length === 0) {
    return sha256FallbackBytes(new Uint8Array(0));
  }
  const formatted = new Array<string>(samples.length);
  for (let i = 0; i < samples.length; i++) {
    formatted[i] = formatFixed4(samples[i]);
  }
  return sha256SyncHex(formatted.join(","));
}

function sanitizeOptionalId(id: string | null | undefined): string {
  if (!id) return "";
  const trimmed = id.trim();
  if (trimmed.includes("|") || trimmed.length > 128) {
    throw new Error("Identifier contains invalid delimiter or exceeds length.");
  }
  return trimmed;
}

export function buildCanonicalPayload(
  hexId: string,
  noisyLat: number,
  noisyLon: number,
  state: KinematicState,
  epochBucket: number,
  targetPoiId: string | null = null,
  targetVehicleId: string | null = null,
  magVariance = 0,
  accelMagnitude64: number[] | null = null,
  rssiSamplesDbm: number[] | null = null
): string {
  if (!HEX_ID_REGEX.test(hexId)) {
    throw new Error("Invalid HexId format; expected HEX-<q>-<r>.");
  }
  if (!Number.isFinite(noisyLat) || noisyLat < -90 || noisyLat > 90) {
    throw new RangeError("noisyLat must be finite within [-90, 90].");
  }
  if (!Number.isFinite(noisyLon) || noisyLon < -180 || noisyLon > 180) {
    throw new RangeError("noisyLon must be finite within [-180, 180].");
  }
  if (!Number.isInteger(state) || state < 0 || state > 3) {
    throw new RangeError("Undefined KinematicState.");
  }
  if (!Number.isSafeInteger(epochBucket)) {
    throw new RangeError("epochBucket must be a safe integer.");
  }

  const poi = sanitizeOptionalId(targetPoiId);
  const veh = sanitizeOptionalId(targetVehicleId);
  const cleanMagVar =
    Number.isFinite(magVariance) && magVariance >= 0 ? magVariance : 0;
  const accelDigest = computeSampleDigest4(accelMagnitude64);
  const rssiDigest = computeSampleDigest4(rssiSamplesDbm);

  return `${PAYLOAD_PREFIX}|${hexId}|${formatFixed6(noisyLat)}|${formatFixed6(noisyLon)}|${state}|${epochBucket}|${poi}|${veh}|${formatFixed6(cleanMagVar)}|${accelDigest}|${rssiDigest}`;
}

function parseCanonicalPayloadMeta(
  payloadCanonical: string
): { hexId: string; epochBucket: number } | null {
  const parts = payloadCanonical.split("|");
  if (parts.length !== 11 || parts[0] !== PAYLOAD_PREFIX) {
    return null;
  }
  if (!HEX_ID_REGEX.test(parts[1])) {
    return null;
  }
  if (!/^-?\d+$/.test(parts[5])) {
    return null;
  }
  const epochBucket = Number(parts[5]);
  if (!Number.isSafeInteger(epochBucket)) {
    return null;
  }
  return { hexId: parts[1], epochBucket };
}

export async function generateSchnorrProof(
  secretKeyX: bigint,
  payloadCanonical: string,
  hexId: string,
  epochBucket: number
): Promise<SchnorrProofDto> {
  if (!HEX_ID_REGEX.test(hexId)) {
    throw new Error("Invalid HexId format.");
  }
  if (!Number.isSafeInteger(epochBucket)) {
    throw new RangeError("epochBucket must be a safe integer.");
  }
  if (secretKeyX <= 0n || secretKeyX >= P256_N) {
    throw new RangeError("Secret key x must be strictly within [1, N - 1].");
  }

  const G = getGenerator();
  const H = await hashToP256(NULLIFIER_GENERATOR_DOMAIN_TAG, epochBucket, hexId);
  const P = pointMultiply(G, secretKeyX);
  const U = pointMultiply(H, secretKeyX);
  if (P.isInfinity || U.isInfinity) {
    throw new Error("Derived public or nullifier point is infinity.");
  }

  const pxHex64 = toHex64(P.x);
  const pyHex64 = toHex64(P.y);
  const uxHex64 = toHex64(U.x);
  const uyHex64 = toHex64(U.y);

  const nullifier = await sha256Hex(
    `${NULLIFIER_HASH_DOMAIN_TAG}|${uxHex64}|${uyHex64}`
  );

  while (true) {
    const k = randomScalar();
    const R1 = pointMultiply(G, k);
    const R2 = pointMultiply(H, k);
    if (R1.isInfinity || R2.isInfinity) continue;

    const r1xHex64 = toHex64(R1.x);
    const r1yHex64 = toHex64(R1.y);
    const r2xHex64 = toHex64(R2.x);
    const r2yHex64 = toHex64(R2.y);

    const challengeInput = [
      DLEQ_CHALLENGE_DOMAIN_TAG,
      toHex64(G.x),
      toHex64(G.y),
      toHex64(H.x),
      toHex64(H.y),
      pxHex64,
      pyHex64,
      uxHex64,
      uyHex64,
      r1xHex64,
      r1yHex64,
      r2xHex64,
      r2yHex64,
      nullifier,
      payloadCanonical,
    ].join("|");

    const challengeHashHex = await sha256Hex(challengeInput);
    const c = mod(BigInt("0x" + challengeHashHex), P256_N);
    if (c === 0n) continue;

    const z = mod(k + c * secretKeyX, P256_N);
    if (z === 0n) continue;

    return {
      publicKey: { xHex: pxHex64, yHex: pyHex64 },
      commitmentR: { xHex: r1xHex64, yHex: r1yHex64 },
      challengeHex: toHex64(c),
      responseZHex: toHex64(z),
      nullifierHash: nullifier,
      epochBucket,
      nullifierPoint: { xHex: uxHex64, yHex: uyHex64 },
      commitmentR2: { xHex: r2xHex64, yHex: r2yHex64 },
    };
  }
}

export async function verifySchnorrProofLocal(
  proof: SchnorrProofDto,
  payloadCanonical: string
): Promise<boolean> {
  try {
    if (
      !proof ||
      !proof.publicKey ||
      !proof.commitmentR ||
      !proof.nullifierPoint ||
      !proof.commitmentR2 ||
      !isCanonicalHex64(proof.nullifierHash)
    ) {
      return false;
    }

    const meta = parseCanonicalPayloadMeta(payloadCanonical);
    if (!meta || meta.epochBucket !== proof.epochBucket) {
      return false;
    }

    const px = fromCanonicalHex64(proof.publicKey.xHex);
    const py = fromCanonicalHex64(proof.publicKey.yHex);
    const r1x = fromCanonicalHex64(proof.commitmentR.xHex);
    const r1y = fromCanonicalHex64(proof.commitmentR.yHex);
    const ux = fromCanonicalHex64(proof.nullifierPoint.xHex);
    const uy = fromCanonicalHex64(proof.nullifierPoint.yHex);
    const r2x = fromCanonicalHex64(proof.commitmentR2.xHex);
    const r2y = fromCanonicalHex64(proof.commitmentR2.yHex);
    const c = fromCanonicalHex64(proof.challengeHex);
    const z = fromCanonicalHex64(proof.responseZHex);

    if (
      !isOnCurve(px, py) ||
      !isOnCurve(r1x, r1y) ||
      !isOnCurve(ux, uy) ||
      !isOnCurve(r2x, r2y)
    ) {
      return false;
    }
    if (c <= 0n || c >= P256_N || z <= 0n || z >= P256_N) return false;

    const expectedNullifier = await sha256Hex(
      `${NULLIFIER_HASH_DOMAIN_TAG}|${toHex64(ux)}|${toHex64(uy)}`
    );
    if (proof.nullifierHash !== expectedNullifier) return false;

    const G = getGenerator();
    const H = await hashToP256(
      NULLIFIER_GENERATOR_DOMAIN_TAG,
      proof.epochBucket,
      meta.hexId
    );

    const challengeInput = [
      DLEQ_CHALLENGE_DOMAIN_TAG,
      toHex64(G.x),
      toHex64(G.y),
      toHex64(H.x),
      toHex64(H.y),
      toHex64(px),
      toHex64(py),
      toHex64(ux),
      toHex64(uy),
      toHex64(r1x),
      toHex64(r1y),
      toHex64(r2x),
      toHex64(r2y),
      proof.nullifierHash,
      payloadCanonical,
    ].join("|");

    const expectedHex = await sha256Hex(challengeInput);
    const expectedC = mod(BigInt("0x" + expectedHex), P256_N);
    if (c !== expectedC) return false;

    const lhs1 = pointMultiply(G, z);
    const rhs1 = pointAdd(
      { x: r1x, y: r1y, isInfinity: false },
      pointMultiply({ x: px, y: py, isInfinity: false }, c)
    );
    if (
      lhs1.isInfinity ||
      rhs1.isInfinity ||
      lhs1.x !== rhs1.x ||
      lhs1.y !== rhs1.y
    ) {
      return false;
    }

    const lhs2 = pointMultiply(H, z);
    const rhs2 = pointAdd(
      { x: r2x, y: r2y, isInfinity: false },
      pointMultiply({ x: ux, y: uy, isInfinity: false }, c)
    );
    return (
      !lhs2.isInfinity &&
      !rhs2.isInfinity &&
      lhs2.x === rhs2.x &&
      lhs2.y === rhs2.y
    );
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
  if (!Number.isFinite(lat) || lat < -90 || lat > 90) {
    throw new RangeError("Latitude must be finite within [-90, 90].");
  }
  if (!Number.isFinite(lon) || lon < -180 || lon > 180) {
    throw new RangeError("Longitude must be finite within [-180, 180].");
  }
  if (!Number.isFinite(epsilon) || epsilon < MIN_GEO_EPSILON) {
    throw new RangeError(
      `Privacy budget epsilon must be finite and >= ${MIN_GEO_EPSILON}.`
    );
  }

  const theta = cryptoUniform() * 2.0 * Math.PI;
  const u = 1e-12 + cryptoUniform() * (1.0 - 2e-12);
  const x = (u - 1.0) / Math.E;
  const w = solveLambertWMinus1(x);
  const radiusMeters = Math.max(0.0, -(w + 1.0) / epsilon);
  if (!Number.isFinite(radiusMeters)) {
    throw new RangeError("Privacy budget epsilon caused non-finite radius.");
  }

  const dLat =
    ((radiusMeters * Math.cos(theta)) / EARTH_RADIUS_METERS) *
    (180.0 / Math.PI);
  const cosLat = Math.cos((lat * Math.PI) / 180.0);
  const safeCosLat = Math.abs(cosLat) < 1e-6 ? 1e-6 : Math.abs(cosLat);
  const dLon =
    ((radiusMeters * Math.sin(theta)) / (EARTH_RADIUS_METERS * safeCosLat)) *
    (180.0 / Math.PI);

  const clampedLat = Math.min(90, Math.max(-90, lat + dLat));
  const wrappedLon = ((((lon + dLon + 180) % 360) + 360) % 360) - 180;
  if (!Number.isFinite(clampedLat) || !Number.isFinite(wrappedLon)) {
    throw new RangeError("Perturbed coordinates must be finite.");
  }

  const roundedLat = Number(clampedLat.toFixed(6));
  const roundedLon = Number(wrappedLon.toFixed(6));

  return {
    noisyLat: roundedLat === 0 ? 0 : roundedLat,
    noisyLon: roundedLon === 0 ? 0 : roundedLon,
    radiusMeters,
  };
}

export function computeVariance(samples: number[]): number {
  if (!samples || samples.length === 0) return 0;
  const clean: number[] = [];
  for (let i = 0; i < samples.length; i++) {
    const v = samples[i];
    if (Number.isFinite(v)) {
      clean.push(Math.min(1e4, Math.max(-1e4, v)));
    }
  }
  if (clean.length === 0) return 0;
  let sum = 0;
  for (let i = 0; i < clean.length; i++) {
    sum += clean[i];
  }
  const mean = sum / clean.length;
  let sq = 0;
  for (let i = 0; i < clean.length; i++) {
    const d = clean[i] - mean;
    sq += d * d;
  }
  const variance = sq / clean.length;
  return Number.isFinite(variance) && variance >= 0 ? variance : 0;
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
  let lastValid = 0;
  for (let i = 0; i < len; i++) {
    const v = accel64[i];
    const safe = Number.isFinite(v) ? Math.min(1e4, Math.max(-1e4, v)) : lastValid;
    m[i] = safe;
    lastValid = safe;
  }
  for (let i = len; i < FFT_SIZE; i++) {
    m[i] = lastValid;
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
    if (rms > 0.09 && peak < 1.8) {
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
  [0.14, 0.07, 0.48, 0.7, 0.18], // Queueing
  [0.95, 0.1, 0.6, 0.38, 0.9], // Walking
  [0.12, 0.95, 0.25, 0.52, 0.95], // InTransit
];

const HMM_EMISSION_SIGMAS: readonly number[][] = [
  [0.12, 0.12, 0.12, 0.65, 0.12], // Idle
  [0.15, 0.14, 0.22, 0.28, 0.2], // Queueing
  [0.45, 0.18, 0.5, 0.24, 0.55], // Walking
  [0.2, 0.45, 0.35, 0.28, 0.55], // InTransit
];

export function classifyKinematicState(
  features: GaitFeatures,
  magVariance: number
): KinematicState {
  const safeStep = Math.min(
    1e6,
    Math.sqrt(
      Math.max(0, Number.isFinite(features.stepBandEnergy) ? features.stepBandEnergy : 0)
    )
  );
  const safeChassis = Math.min(
    1e6,
    Math.sqrt(
      Math.max(
        0,
        Number.isFinite(features.chassisBandEnergy) ? features.chassisBandEnergy : 0
      )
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
  const safeVar = Math.min(
    1e6,
    Math.sqrt(
      Math.max(0, Number.isFinite(magVariance) ? magVariance : 0)
    )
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
    if (Number.isFinite(logProb) && logProb > bestLogProb) {
      bestLogProb = logProb;
      bestState = state as KinematicState;
    }
  }

  return bestState;
}

function gaussianNoise(): number {
  const u1 = Math.max(1e-7, cryptoUniform());
  const u2 = cryptoUniform();
  return Math.sqrt(-2.0 * Math.log(u1)) * Math.cos(2.0 * Math.PI * u2);
}

export function generateSyntheticWaveform(
  preset: KinematicState,
  noiseLevel: number,
  phaseOffset = 0
): { accel64: number[]; rssiDbm: number[]; magVariance: number } {
  const accel64 = new Array<number>(FFT_SIZE);
  const safeNoiseLevel =
    Number.isFinite(noiseLevel) && noiseLevel >= 0 ? Math.min(noiseLevel, 10) : 0;
  const safePhaseOffset = Number.isFinite(phaseOffset) ? phaseOffset : 0;

  for (let n = 0; n < FFT_SIZE; n++) {
    const t = n / SAMPLE_RATE_HZ;
    const noise = gaussianNoise() * (0.03 + safeNoiseLevel * 0.45);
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
            0.52 * Math.sin(2.0 * Math.PI * 1.05 * t + safePhaseOffset) +
            0.18 * Math.cos(2.0 * Math.PI * 2.1 * t);
        }
        val += noise * 0.7;
        break;
      }
      case KinematicState.Walking: {
        val +=
          1.85 * Math.sin(2.0 * Math.PI * 1.5 * t + safePhaseOffset) +
          0.45 * Math.sin(2.0 * Math.PI * 3.0 * t + safePhaseOffset * 0.5) +
          noise;
        break;
      }
      case KinematicState.InTransit: {
        val +=
          1.45 * Math.sin(2.0 * Math.PI * 5.25 * t + safePhaseOffset) +
          0.65 * Math.sin(2.0 * Math.PI * 4.0 * t + safePhaseOffset * 0.7) +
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
    default:
      return "Desconhecido";
  }
}

export { SAMPLE_RATE_HZ };
