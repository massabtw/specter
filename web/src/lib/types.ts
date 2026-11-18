export type IssueSeverity = "Info" | "Warning" | "Error" | "Critical";

export type StackLayer =
  | "Sql"
  | "Dapper"
  | "CSharp"
  | "AspNetEndpoint"
  | "TypeScript"
  | "Architecture";

export type RawIssueSeverity = IssueSeverity | number | string;
export type RawStackLayer = StackLayer | number | string;

export interface DiagnosticIssue {
  ruleId: string;
  title: string;
  severity: RawIssueSeverity;
  layer: RawStackLayer;
  filePath: string;
  lineNumber: number;
  codeSnippet: string;
  rootCause: string;
  suggestedFix: string;
  relatedSymbol?: string | null;
}

export interface HypergraphNode {
  id: string;
  label: string;
  layer: RawStackLayer;
  filePath: string;
  lineNumber: number;
  fragilityPageRank: number;
  downstreamDependents: number;
  hasError: boolean;
}

export interface HypergraphEdge {
  sourceId: string;
  targetId: string;
  relationType: string;
}

export interface BlastRadiusReport {
  targetNodeId: string;
  riskScore0To100: number;
  impactedNodes: HypergraphNode[];
  impactedEndpoints: string[];
  impactedTsFiles: string[];
  detectedCycles: string[][];
}

export interface ScanReportDto {
  repoPath: string;
  scannedAtUtc: string;
  totalFilesScanned: number;
  prRiskScore: number;
  issues: DiagnosticIssue[];
  nodes: HypergraphNode[];
  edges: HypergraphEdge[];
  cycles: string[][];
}

export interface WiretapCassetteDto {
  id: string;
  capturedAtUtc: string;
  httpMethod: string;
  pathAndQuery: string;
  statusCode: number;
  durationMs: number;
  requestHeadersJson: string;
  requestBody: string;
  responseBody: string;
  merkleHash: string;
}

export interface JsonFieldDiff {
  jsonPath: string;
  diffType: "Added" | "Removed" | "TypeChanged" | "ValueChanged" | string;
  oldValue: string | null;
  newValue: string | null;
}

export interface ReplayComparisonDto {
  cassetteId: string;
  targetUrl: string;
  samplesCount: number;
  baselineMs: number;
  candidateMeanMs: number;
  candidateP95Ms: number;
  welchTStatistic: number;
  welchPValue: number;
  isPerformanceRegression: boolean;
  isPayloadIdentical: boolean;
  payloadDiffs: JsonFieldDiff[];
}

export const STACK_LAYERS: readonly StackLayer[] = [
  "Sql",
  "Dapper",
  "CSharp",
  "AspNetEndpoint",
  "TypeScript",
  "Architecture",
] as const;

export const ISSUE_SEVERITIES: readonly IssueSeverity[] = [
  "Critical",
  "Error",
  "Warning",
  "Info",
] as const;

export const RULE_CODES = [
  { code: "SPC001", label: "Unmapped SQL Column" },
  { code: "SPC002", label: "Unfilled Required DTO Property" },
  { code: "SPC003", label: "Missing SQL Parameter" },
  { code: "SPC004", label: "Unused SQL Parameter" },
  { code: "SPC005", label: "Unindexed SQL Predicate" },
  { code: "SPC006", label: "N+1 Query Inside Async Loop" },
  { code: "SPC007", label: "Missing Frontend Field" },
  { code: "SPC008", label: "Nullability Drift (C# vs TS)" },
  { code: "SPC009", label: "Cross-Stack Type Mismatch" },
  { code: "SPC010", label: "Architectural Dependency Cycle" },
] as const;

export function normalizeSeverity(value: RawIssueSeverity): IssueSeverity {
  if (typeof value === "number") {
    switch (value) {
      case 0:
        return "Info";
      case 1:
        return "Warning";
      case 2:
        return "Error";
      case 3:
        return "Critical";
      default:
        return "Info";
    }
  }
  const normalized = String(value ?? "").trim().toLowerCase();
  if (normalized === "3" || normalized === "critical") return "Critical";
  if (normalized === "2" || normalized === "error") return "Error";
  if (normalized === "1" || normalized === "warning") return "Warning";
  return "Info";
}

export function normalizeLayer(value: RawStackLayer): StackLayer {
  if (typeof value === "number") {
    switch (value) {
      case 0:
        return "Sql";
      case 1:
        return "Dapper";
      case 2:
        return "CSharp";
      case 3:
        return "AspNetEndpoint";
      case 4:
        return "TypeScript";
      case 5:
        return "Architecture";
      default:
        return "Architecture";
    }
  }
  const normalized = String(value ?? "").trim().toLowerCase();
  if (normalized === "0" || normalized === "sql") return "Sql";
  if (normalized === "1" || normalized === "dapper") return "Dapper";
  if (normalized === "2" || normalized === "csharp" || normalized === "c#") return "CSharp";
  if (
    normalized === "3" ||
    normalized === "aspnetendpoint" ||
    normalized === "endpoint"
  ) {
    return "AspNetEndpoint";
  }
  if (normalized === "4" || normalized === "typescript" || normalized === "ts") {
    return "TypeScript";
  }
  if (normalized === "5" || normalized === "architecture" || normalized === "arch") {
    return "Architecture";
  }
  return "Architecture";
}

export interface LayerVisualMeta {
  label: string;
  shortLabel: string;
  color: string;
  bgClass: string;
  textClass: string;
  borderClass: string;
  laneOrder: number;
}

export const LAYER_META: Record<StackLayer, LayerVisualMeta> = {
  Sql: {
    label: "SQL Schema",
    shortLabel: "SQL",
    color: "#10B981",
    bgClass: "bg-emerald-500/15",
    textClass: "text-emerald-400",
    borderClass: "border-emerald-500/35",
    laneOrder: 0,
  },
  Dapper: {
    label: "Dapper Query",
    shortLabel: "Dapper",
    color: "#3B82F6",
    bgClass: "bg-blue-500/15",
    textClass: "text-blue-400",
    borderClass: "border-blue-500/35",
    laneOrder: 1,
  },
  CSharp: {
    label: "C# / DTO",
    shortLabel: "C#",
    color: "#3B82F6",
    bgClass: "bg-blue-500/15",
    textClass: "text-blue-300",
    borderClass: "border-blue-500/35",
    laneOrder: 2,
  },
  AspNetEndpoint: {
    label: "ASP.NET Endpoint",
    shortLabel: "Endpoint",
    color: "#8B5CF6",
    bgClass: "bg-violet-500/15",
    textClass: "text-violet-400",
    borderClass: "border-violet-500/35",
    laneOrder: 3,
  },
  TypeScript: {
    label: "TypeScript Client",
    shortLabel: "TS",
    color: "#F59E0B",
    bgClass: "bg-amber-500/15",
    textClass: "text-amber-400",
    borderClass: "border-amber-500/35",
    laneOrder: 4,
  },
  Architecture: {
    label: "Architecture",
    shortLabel: "Arch",
    color: "#06B6D4",
    bgClass: "bg-cyan-500/15",
    textClass: "text-cyan-400",
    borderClass: "border-cyan-500/35",
    laneOrder: 5,
  },
};

export interface SeverityVisualMeta {
  rank: number;
  color: string;
  bgClass: string;
  textClass: string;
  borderClass: string;
}

export const SEVERITY_META: Record<IssueSeverity, SeverityVisualMeta> = {
  Critical: {
    rank: 4,
    color: "#F43F5E",
    bgClass: "bg-rose-500/15",
    textClass: "text-rose-400",
    borderClass: "border-rose-500/40",
  },
  Error: {
    rank: 3,
    color: "#EF4444",
    bgClass: "bg-red-500/15",
    textClass: "text-red-400",
    borderClass: "border-red-500/40",
  },
  Warning: {
    rank: 2,
    color: "#F59E0B",
    bgClass: "bg-amber-500/15",
    textClass: "text-amber-400",
    borderClass: "border-amber-500/40",
  },
  Info: {
    rank: 1,
    color: "#38BDF8",
    bgClass: "bg-sky-500/15",
    textClass: "text-sky-400",
    borderClass: "border-sky-500/40",
  },
};

export const ERROR_NODE_COLOR = "#EF4444";

export function extractRuleCode(ruleId: string): string {
  const match = /^SPC\d{3}/i.exec(ruleId.trim());
  return match ? match[0].toUpperCase() : ruleId.trim().toUpperCase();
}

export function formatShortPath(filePath: string): string {
  const normalized = filePath.replace(/\\/g, "/");
  const idx = normalized.lastIndexOf("SampleCommerceRepo/");
  if (idx >= 0) {
    return normalized.slice(idx);
  }
  const parts = normalized.split("/");
  if (parts.length <= 3) return normalized;
  return parts.slice(-3).join("/");
}
