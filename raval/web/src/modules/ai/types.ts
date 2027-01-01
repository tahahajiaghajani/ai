// Types of /api/ai (the server serialises enums as camelCase strings).

export type AiPriority = "interactive" | "standard" | "background" | "bulk";
export type AiCapability = "chat" | "chatLarge" | "embed" | "rerank";
export type ModelRole = AiCapability;

export interface AiCapabilityStatus {
  capability: AiCapability;
  available: boolean;
  model?: string | null;
  provider?: string | null;
  state: string;
  message?: string | null;
}

export interface AiStatusResponse {
  enabled: boolean;
  capabilities: AiCapabilityStatus[];
  queued: number;
  running: number;
  pressure: string;
  features: Record<string, boolean>;
  quota: { daily: number; used?: number | null };
  assistant: { enabled: boolean; maxTokens: number; maxInputChars: number };
}

// ---- server-sent events of streamed answers (/api/ai/chat, and other modules' streams of the same shape)
export interface AiQueueEvent {
  type: "queue";
  /** queued | loading (model is being loaded) | paused (waiting for resources) | running */
  state: string;
  position: number;
  /** estimated seconds until the answer starts */
  eta: number;
}
export interface AiDeltaEvent {
  type: "delta";
  text: string;
}
export interface AiFinalEvent {
  type: "final";
  model: string;
  provider: string;
  tokensIn: number;
  tokensOut: number;
  queueMs: number;
  durationMs: number;
  /** extra data a module adds to its final event (e.g. citations) */
  extra?: any;
}
export interface AiErrorEvent {
  type: "error";
  status?: number;
  code?: string;
  title: string;
  retryAfter?: number | null;
}
export type AiStreamEvent = AiQueueEvent | AiDeltaEvent | AiFinalEvent | AiErrorEvent;

export interface AiStreamError {
  title: string;
  code?: string;
  status?: number;
  retryAfter?: number | null;
}

// ---- administration
export interface LlamaDevice {
  backend: string;
  index: number;
  name: string;
  totalMb: number;
  freeMb: number;
}
export interface LlamaBuild {
  backend: string;
  executable: string;
  devices: LlamaDevice[];
  probeError?: string | null;
}
export interface RuntimeRole {
  role: ModelRole;
  state: "off" | "stopped" | "unloaded" | "loading" | "ready" | "backoff" | "failed";
  message?: string | null;
  model?: string | null;
  modelTitle?: string | null;
  backend?: string | null;
  port?: number | null;
  pid?: number | null;
  gpuLayers?: number | null;
  fullOffload: boolean;
  threads?: number | null;
  parallel?: number | null;
  contextPerSlot?: number | null;
  startedAt?: string | null;
  readyAt?: string | null;
  lastUsedAt?: string | null;
  inFlight: number;
  restarts: number;
  loadSeconds?: number | null;
  estimatedRamMb?: number | null;
  estimatedVramMb?: number | null;
  warnings: string[];
  commandLine?: string | null;
  recentOutput: string[];
}
export interface RuntimeSnapshot {
  enabled: boolean;
  llamaDir: string;
  builds: LlamaBuild[];
  roles: RuntimeRole[];
}

export interface GpuInfo {
  name: string;
  vendor: string;
  totalMb: number;
  freeMb: number;
}
export interface HardwareInfo {
  os: string;
  machine: string;
  logicalCores: number;
  physicalCores: number;
  avx2: boolean;
  avx512: boolean;
  totalRamMb: number;
  availableRamMb: number;
  dataDiskFreeMb: number;
  gpus: GpuInfo[];
}

export interface ClassMetrics {
  priority: AiPriority;
  waitP50Ms: number;
  waitP95Ms: number;
  completed: number;
  rejected: number;
}
export interface AiMetrics {
  waitP50Ms: number;
  waitP95Ms: number;
  tokensPerSecond: number;
  generationTokensPerSecond: number;
  completedLastHour: number;
  errorsLastHour: number;
  timeoutsLastHour: number;
  cancelledLastHour: number;
  rejectedLastHour: number;
  tokensLastHour: number;
  totalCompleted: number;
  totalRejected: number;
  classes: ClassMetrics[];
}

export interface AiOverview {
  status: { enabled: boolean; capabilities: AiCapabilityStatus[]; queued: number; running: number; pressure: string };
  embeddingModel?: string | null;
  embeddingDimensions: number;
  runtime: RuntimeSnapshot;
  profile: { tier: string; aiSlots: number; aiContext: number; aiThreads: number; modelTier: string };
  hardware: HardwareInfo;
  pressure: string;
  availableRamMb: number;
  queue: { waiting: number; running: number };
  metrics: AiMetrics;
  settings: { enabled: boolean; slots: number; dailyTokenQuota: number; perUserConcurrency: number; maxQueue: number };
}

export interface ModelEntry {
  name: string;
  title?: string | null;
  file: string;
  role: ModelRole;
  ctx?: number | null;
  sha256?: string | null;
  size: number;
  licence?: string | null;
  tier?: string | null;
  dims?: number | null;
  args?: string[] | null;
  active: boolean;
  source?: string | null;
  addedAt?: string | null;
  verifiedAt?: string | null;
  status?: string | null;
  error?: string | null;
  architecture?: string | null;
  layers?: number | null;
  trainCtx?: number | null;
  sizeLabel?: string | null;
  suitable: boolean;
  inUse: boolean;
}
export interface ModelFile {
  file: string;
  size: number;
  gguf: boolean;
  suggestedRole: ModelRole;
  suggestedName: string;
}
export interface ModelsResponse {
  dir: string;
  /** Why models.json could not be read (nothing is written to it until it is fixed). */
  manifestError?: string | null;
  profileTier: string;
  models: ModelEntry[];
  unlisted: ModelFile[];
}

export interface ProviderModels {
  chat?: string | null;
  chatLarge?: string | null;
  embed?: string | null;
  rerank?: string | null;
}
export interface ProviderOptions {
  external: boolean;
  useProxy: boolean;
  contextTokens: number;
  jsonSchema: "auto" | "on" | "off";
  /** "google": Google AI Studio, edited on its own tab in the web edition */
  service?: string | null;
}
export interface Provider {
  id: string;
  name: string;
  kind: "managed" | "openai";
  baseUrl?: string | null;
  apiKey?: string | null;
  models: ProviderModels;
  enabled: boolean;
  priority: number;
  maxConcurrency: number;
  options: ProviderOptions;
  createdAt: string;
  updatedAt: string;
  managed: boolean;
}
export interface ProviderTarget {
  id: string;
  role: ModelRole;
  model?: string | null;
  capacity: number;
  breaker: "closed" | "open" | "halfOpen";
  retryIn: number;
  lastError?: string | null;
  lastFailureAt?: string | null;
}
export interface ProviderRow {
  provider: Provider;
  targets: ProviderTarget[];
}
export interface ProviderTestResult {
  ok: boolean;
  checks: { name: string; model?: string | null; ok: boolean; ms: number; detail?: string | null }[];
}

// ---- the connection to Google AI Studio (server: GoogleAdmin)
export interface GoogleModel {
  id: string;
  use: "chat" | "embed";
  /** whether Google's free tier has it */
  free: boolean;
  note: string;
}
export interface GoogleConnection {
  provider: {
    id: string;
    name: string;
    enabled: boolean;
    apiKey?: string | null;
    /** chat models in the order they are asked */
    models: string[];
    large?: string | null;
    embed?: string | null;
    updatedAt: string;
  } | null;
  aiEnabled: boolean;
  allowed: boolean;
  masked: boolean;
  known: GoogleModel[];
  defaults: { models: string[]; embed: string };
  maxModels: number;
  /** when Google counts the daily quotas anew */
  resetAt: string;
  targets: { role: ModelRole; model: string; state: "ready" | "resting" | "failing"; until?: string | null; lastError?: string | null }[];
}
export interface GoogleTest extends ProviderTestResult {
  /** the key is worth keeping: a chat model answered, or would but for something that passes (a used-up quota) */
  taken: boolean;
  /** chat models the key may use */
  available: string[];
}

export interface TargetSnapshot {
  id: string;
  providerId: string;
  provider: string;
  role: ModelRole;
  model?: string | null;
  state: string;
  message?: string | null;
  capacity: number;
  limit: number;
  reserved: number;
  running: number;
  runningByClass: number[];
  waiting: number[];
  avgServiceSeconds: number;
  completed: number;
  failed: number;
  external: boolean;
  group: number;
}
export interface QueueItem {
  id: number;
  target: string;
  state: "waiting" | "running";
  priority: AiPriority;
  feature: string;
  userId?: string | null;
  user?: string | null;
  kind: "chat" | "embed" | "rerank";
  waitSeconds: number;
  runSeconds?: number | null;
  position: number;
  eta: number;
  queueState?: string | null;
  attempts: number;
}
export interface QueueResponse {
  pressure: string;
  bulkAllowed: boolean;
  waiting: number;
  running: number;
  waitingByClass: number[];
  runningByClass: number[];
  targets: TargetSnapshot[];
  items: QueueItem[];
  metrics: AiMetrics;
}

export interface UsageDay {
  day: string;
  calls: number;
  ok: number;
  errors: number;
  rejected: number;
  cancelled: number;
  tokensIn: number;
  tokensOut: number;
  avgQueueMs: number;
  p95QueueMs: number;
  avgDurationMs: number;
}
export interface UsageResponse {
  days: number;
  from: string;
  perDay: UsageDay[];
  byFeature: { feature: string; calls: number; ok: number; errors: number; rejected: number; tokensIn: number; tokensOut: number; avgDurationMs: number }[];
  byUser: { userId?: string | null; name: string; calls: number; tokens: number }[];
  byModel: { provider: string; model: string; calls: number; ok: number; tokensIn: number; tokensOut: number; avgFirstTokenMs: number }[];
  byPriority: { priority: string; calls: number; avgQueueMs: number; p95QueueMs: number }[];
  byStatus: { status: string; calls: number }[];
}

export interface PromptInfo {
  key: string;
  title: string;
  description?: string | null;
  default: string;
  override?: string | null;
  updatedAt?: string | null;
  updatedBy?: string | null;
}

/** The "ai" settings section (/api/admin/settings/ai). */
export interface AiSettings {
  enabled: boolean;
  features: Record<string, boolean>;
  slots: number;
  reservedInteractiveSlots: number;
  perUserConcurrency: number;
  maxQueue: number;
  maxQueuePerUser: number;
  maxInteractiveWaitSeconds: number;
  agingSeconds: number;
  adaptiveConcurrency: boolean;
  targetFirstTokenMs: number;
  minTokensPerSecond: number;
  embedBatchSize: number;
  dailyTokenQuota: number;
  interactiveTimeoutSeconds: number;
  standardTimeoutSeconds: number;
  backgroundTimeoutSeconds: number;
  bulkTimeoutSeconds: number;
  stallTimeoutSeconds: number;
  brownoutMaxTokens: number;
  brownoutContextTokens: number;
  backend: "auto" | "cpu" | "vulkan" | "cuda";
  gpuLayers: number;
  contextPerSlot: number;
  threads: number;
  preloadChat: boolean;
  idleUnloadMinutes: number;
  unloadIdleOnlyUnderPressure: boolean;
  loadTimeoutSeconds: number;
  extraArgs: string[];
  sensitiveData: "none" | "redact_external" | "redact_all";
  allowExternalProviders: boolean;
  assistantMaxTokens: number;
  assistantMaxInputChars: number;
}
