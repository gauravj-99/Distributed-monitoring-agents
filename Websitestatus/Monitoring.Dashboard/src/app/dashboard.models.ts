export interface PagedResponse<T> {
  items: T[];
  page: number;
  pageSize: number;
  totalCount: number;
  hasNextPage: boolean;
}

export interface ServerSummary {
  serverId: string;
  machineName: string;
  hostname: string;
  operatingSystem: string;
  agentVersion: string;
  currentHealth: string;
  connectivityStatus: string;
  lastSeenAtUtc: string | null;
  lastMetricCollectedAtUtc: string | null;
}

export interface TelemetrySample {
  serverId: string;
  sessionId: string;
  sequenceNumber: number;
  timestampUtc: string;
  overallHealth: string;
  metrics: AgentTelemetryEnvelope;
}

export interface AgentTelemetryEnvelope {
  serverId: string;
  collectedAtUtc: string;
  overallHealth: string;
  cpu: { usagePercentage: number; health: string };
  memory: { usagePercentage: number; health: string };
  disks: Array<{ name: string; usagePercentage: number | null; health: string }>;
  networkInterfaces: Array<{
    name: string;
    receivedBytesPerSecond: number | null;
    sentBytesPerSecond: number | null;
  }>;
}

export interface AlertHistoryItem {
  alertId: number;
  serverId: string;
  ruleName: string;
  metricName: string;
  severity: string;
  status: string;
  observedValue: number;
  triggeredAtUtc: string;
  acknowledgedBy: string | null;
}

export interface AlertLifecycleEvent {
  eventType: 'Triggered' | 'Resolved';
  alertId: number;
  serverId: string;
  ruleName: string;
  severity: string;
  occurredAtUtc: string;
}

export interface ServerRealtimeStatus {
  serverId: string;
  currentHealth: string | null;
  connectivityStatus: string | null;
  changedAtUtc: string;
}
