import { DatePipe } from '@angular/common';
import { HttpErrorResponse } from '@angular/common/http';
import { Component, OnDestroy, OnInit, signal } from '@angular/core';
import { Subscription } from 'rxjs';
import { AuthenticationService } from './authentication.service';
import { DashboardApiService } from './dashboard-api.service';
import {
  AlertHistoryItem,
  AgentTelemetryEnvelope,
  ServerRealtimeStatus,
  ServerSummary,
  TelemetrySample,
} from './dashboard.models';
import { MonitoringSignalRService } from './monitoring-signalr.service';

@Component({
  imports: [DatePipe],
  selector: 'app-root',
  styleUrl: './app.css',
  templateUrl: './app.html',
})
export class App implements OnInit, OnDestroy {
  readonly servers = signal<ServerSummary[]>([]);
  readonly selectedServerId = signal('');
  readonly latestMetrics = signal<AgentTelemetryEnvelope | null>(null);
  readonly history = signal<TelemetrySample[]>([]);
  readonly alerts = signal<AlertHistoryItem[]>([]);
  readonly error = signal('');
  readonly notification = signal('');
  readonly accountName = signal('');

  private readonly subscriptions = new Subscription();

  constructor(
    readonly authentication: AuthenticationService,
    private readonly api: DashboardApiService,
    private readonly realtime: MonitoringSignalRService,
  ) {
    this.subscriptions.add(
      realtime.metricsReceived.subscribe((metrics) => {
        if (metrics.serverId === this.selectedServerId()) {
          this.latestMetrics.set(metrics.metrics);
          this.history.update((items) =>
            [...items.filter((item) =>
              item.sessionId !== metrics.sessionId ||
              item.sequenceNumber !== metrics.sequenceNumber), metrics].slice(-100),
          );
        }
      }),
    );
    this.subscriptions.add(
      realtime.statusReceived.subscribe((status) => this.applyStatus(status)),
    );
    this.subscriptions.add(
      realtime.alertReceived.subscribe(async (alert) => {
        this.notification.set(
          `New ${alert.severity} alert: ${alert.ruleName} on ${alert.serverId}`,
        );
        await this.loadAlerts();
      }),
    );
    this.subscriptions.add(
      realtime.alertResolved.subscribe(async (alert) => {
        this.notification.set(`Alert ${alert.alertId} was resolved.`);
        await this.loadAlerts();
      }),
    );
  }

  ngOnInit(): void {
    if (this.authentication.account()) {
      void this.loadDashboard();
    }
  }

  ngOnDestroy(): void {
    this.subscriptions.unsubscribe();
    void this.realtime.stop();
  }

  async signIn(): Promise<void> {
    this.error.set('');
    try {
      await this.authentication.signIn();
    } catch (error) {
      this.showError(error);
    }
  }

  async signOut(): Promise<void> {
    await this.realtime.stop();
    await this.authentication.signOut();
  }

  async onServerChange(event: Event): Promise<void> {
    const select = event.target as HTMLSelectElement;
    await this.selectServer(select.value);
  }

  async acknowledge(alert: AlertHistoryItem): Promise<void> {
    const acknowledgedBy =
      this.authentication.account()?.name ??
      this.authentication.account()?.username ??
      'dashboard user';
    this.error.set('');
    try {
      await this.api.acknowledgeAlert(alert.alertId, acknowledgedBy);
      this.notification.set(`Alert ${alert.alertId} acknowledged.`);
      await this.loadAlerts();
    } catch (error) {
      this.showError(error);
    }
  }

  selectedServer(): ServerSummary | undefined {
    return this.servers().find((server) => server.serverId === this.selectedServerId());
  }

  maxDiskUsage(): number | null {
    const values = this.latestMetrics()?.disks
      .map((disk) => disk.usagePercentage)
      .filter((value): value is number => value !== null);
    return values?.length ? Math.max(...values) : null;
  }

  receiveRate(): number | string {
    const rates = this.latestMetrics()?.networkInterfaces
      .map((item) => item.receivedBytesPerSecond)
      .filter((value): value is number => value !== null);
    return rates?.length ? Math.round(rates.reduce((sum, value) => sum + value, 0)) : '--';
  }

  recentHistory(): TelemetrySample[] {
    return this.history().slice(-10).reverse();
  }

  healthClass(status: string): string {
    return `status-${status.toLowerCase()}`;
  }

  connectivityClass(status: string): string {
    return `status-${status.toLowerCase()}`;
  }

  private async loadDashboard(): Promise<void> {
    const account = this.authentication.account();
    if (!account) {
      return;
    }

    this.accountName.set(account.name ?? account.username);
    this.error.set('');
    try {
      const [serverPage, alertPage] = await Promise.all([
        this.api.getServers(),
        this.api.getAlerts(),
      ]);
      this.servers.set(serverPage.items);
      this.alerts.set(alertPage);
      const initialServer = serverPage.items[0]?.serverId ?? '';
      if (initialServer) {
        await this.selectServer(initialServer);
      }
    } catch (error) {
      this.showError(error);
    }
  }

  private async selectServer(serverId: string): Promise<void> {
    this.selectedServerId.set(serverId);
    this.latestMetrics.set(null);
    this.history.set([]);
    if (!serverId) {
      return;
    }

    this.error.set('');
    const [sampleResult, historyResult] = await Promise.allSettled([
      this.api.getLatestMetrics(serverId),
      this.api.getHistory(serverId),
    ]);
    if (sampleResult.status === 'fulfilled') {
      const sample = sampleResult.value;
      this.latestMetrics.set(sample.metrics);
    } else if (
      !(sampleResult.reason instanceof HttpErrorResponse &&
        sampleResult.reason.status === 404)
    ) {
      this.showError(sampleResult.reason);
    }

    if (historyResult.status === 'fulfilled') {
      this.history.set(historyResult.value.items);
    } else {
      this.showError(historyResult.reason);
    }

    try {
      await this.realtime.subscribeToServer(serverId);
    } catch (error) {
      this.showError(error);
    }
  }

  private async loadAlerts(): Promise<void> {
    try {
      const page = await this.api.getAlerts();
      this.alerts.set(page);
    } catch (error) {
      this.showError(error);
    }
  }

  private applyStatus(status: ServerRealtimeStatus): void {
    this.servers.update((servers) =>
      servers.map((server) =>
        server.serverId === status.serverId
          ? {
              ...server,
              currentHealth: status.currentHealth ?? server.currentHealth,
              connectivityStatus:
                status.connectivityStatus ?? server.connectivityStatus,
            }
          : server,
      ),
    );
  }

  private showError(error: unknown): void {
    this.error.set(
      error instanceof Error ? error.message : 'The dashboard request failed.',
    );
  }
}
