import type {
  BlastRadiusReport,
  ReplayComparisonDto,
  ScanReportDto,
  WiretapCassetteDto,
} from "./types";

export function getApiBaseUrl(): string {
  const raw = process.env.NEXT_PUBLIC_SPECTER_API_URL ?? "http://localhost:4400";
  const trimmed = raw.trim();
  return (trimmed.length > 0 ? trimmed : "http://localhost:4400").replace(/\/+$/, "");
}

async function parseErrorMessage(res: Response): Promise<string> {
  try {
    const rawText = await res.text();
    if (rawText.trim().length > 0) {
      const contentType = res.headers.get("content-type") ?? "";
      if (contentType.includes("application/json") || rawText.trim().startsWith("{")) {
        try {
          const data = JSON.parse(rawText) as Record<string, unknown>;
          const msg = data.error ?? data.detail ?? data.title ?? data.message;
          if (typeof msg === "string" && msg.length > 0) {
            return msg;
          }
        } catch {
          // Fall through to raw text
        }
      }
      return rawText.trim().slice(0, 240);
    }
  } catch {
    // Fall through to status text
  }
  return `HTTP ${res.status} ${res.statusText || "Request failed"}`;
}

async function requestJson<T>(path: string, init?: RequestInit): Promise<T> {
  const url = `${getApiBaseUrl()}${path}`;
  const res = await fetch(url, {
    ...init,
    headers: {
      "Content-Type": "application/json",
      ...(init?.headers ?? {}),
    },
    cache: "no-store",
  });

  if (!res.ok) {
    const message = await parseErrorMessage(res);
    throw new Error(message);
  }

  return (await res.json()) as T;
}

export interface HealthResponse {
  ok: boolean;
  statusText: string;
}

export async function checkHealth(signal?: AbortSignal): Promise<HealthResponse> {
  const url = `${getApiBaseUrl()}/health`;
  const res = await fetch(url, { cache: "no-store", signal });
  if (!res.ok) {
    return { ok: false, statusText: `HTTP ${res.status}` };
  }
  try {
    const text = await res.text();
    if (!text) return { ok: true, statusText: "healthy" };
    try {
      const parsed = JSON.parse(text) as { status?: string };
      return { ok: true, statusText: parsed.status ?? "healthy" };
    } catch {
      return { ok: true, statusText: text.slice(0, 40) };
    }
  } catch {
    return { ok: true, statusText: "healthy" };
  }
}

export async function scanRepository(
  repoPath?: string,
  signal?: AbortSignal
): Promise<ScanReportDto> {
  const trimmed = repoPath?.trim();
  return requestJson<ScanReportDto>("/api/v1/scan", {
    method: "POST",
    signal,
    body: JSON.stringify(trimmed ? { repoPath: trimmed } : {}),
  });
}

export async function fetchBlastRadius(
  nodeId: string,
  repoPath?: string,
  signal?: AbortSignal
): Promise<BlastRadiusReport> {
  const trimmed = repoPath?.trim();
  return requestJson<BlastRadiusReport>("/api/v1/blast-radius", {
    method: "POST",
    signal,
    body: JSON.stringify(
      trimmed ? { repoPath: trimmed, nodeId } : { nodeId }
    ),
  });
}

export async function searchWiretap(
  query?: string,
  signal?: AbortSignal
): Promise<WiretapCassetteDto[]> {
  const q = query?.trim() ?? "";
  const qs = q.length > 0 ? `?q=${encodeURIComponent(q)}` : "";
  return requestJson<WiretapCassetteDto[]>(`/api/v1/wiretap${qs}`, {
    method: "GET",
    signal,
  });
}

export interface RecordWiretapRequest {
  httpMethod?: string;
  pathAndQuery?: string;
  statusCode?: number;
  durationMs?: number;
  requestHeadersJson?: string;
  requestBody?: string;
  responseBody?: string;
  targetUrl?: string;
}

export async function recordWiretap(
  payload: RecordWiretapRequest = {},
  signal?: AbortSignal
): Promise<WiretapCassetteDto> {
  return requestJson<WiretapCassetteDto>("/api/v1/wiretap/record", {
    method: "POST",
    signal,
    body: JSON.stringify(payload),
  });
}

export interface ReplayWiretapRequest {
  cassetteId: string;
  targetUrl?: string;
  samplesCount?: number;
}

export async function replayWiretap(
  payload: ReplayWiretapRequest,
  signal?: AbortSignal
): Promise<ReplayComparisonDto> {
  const body: ReplayWiretapRequest = {
    cassetteId: payload.cassetteId,
    samplesCount: payload.samplesCount ?? 5,
  };
  if (payload.targetUrl && payload.targetUrl.trim().length > 0) {
    body.targetUrl = payload.targetUrl.trim();
  }
  return requestJson<ReplayComparisonDto>("/api/v1/wiretap/replay", {
    method: "POST",
    signal,
    body: JSON.stringify(body),
  });
}
