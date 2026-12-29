import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { environment } from '../environments/environment';
import {
  AlertHistoryItem,
  PagedResponse,
  ServerSummary,
  TelemetrySample,
} from './dashboard.models';

@Injectable({ providedIn: 'root' })
export class DashboardApiService {
  private readonly http = inject(HttpClient);
  private readonly baseUrl = environment.apiBaseUrl.replace(/\/$/, '');

  getServers(): Promise<PagedResponse<ServerSummary>> {
    return firstValueFrom(
      this.http.get<PagedResponse<ServerSummary>>(
        `${this.baseUrl}/servers?page=1&pageSize=100`,
      ),
    );
  }

  getLatestMetrics(serverId: string): Promise<TelemetrySample> {
    return firstValueFrom(
      this.http.get<TelemetrySample>(
        `${this.baseUrl}/metrics/${encodeURIComponent(serverId)}/latest`,
      ),
    );
  }

  getHistory(serverId: string): Promise<PagedResponse<TelemetrySample>> {
    return this.fetchHistoryPage(serverId, 1).then((firstPage) => {
      const lastPage = Math.max(
        1,
        Math.ceil(firstPage.totalCount / firstPage.pageSize),
      );
      return lastPage === 1
        ? firstPage
        : this.fetchHistoryPage(serverId, lastPage);
    });
  }

  private fetchHistoryPage(
    serverId: string,
    page: number,
  ): Promise<PagedResponse<TelemetrySample>> {
    return firstValueFrom(
      this.http.get<PagedResponse<TelemetrySample>>(
        `${this.baseUrl}/metrics/${encodeURIComponent(serverId)}/history?page=${page}&pageSize=100`,
      ),
    );
  }

  async getAlerts(): Promise<AlertHistoryItem[]> {
    const [openAlerts, acknowledgedAlerts] = await Promise.all([
      firstValueFrom(
        this.http.get<PagedResponse<AlertHistoryItem>>(
          `${this.baseUrl}/alerts?status=open&page=1&pageSize=200`,
        ),
      ),
      firstValueFrom(
        this.http.get<PagedResponse<AlertHistoryItem>>(
          `${this.baseUrl}/alerts?status=acknowledged&page=1&pageSize=200`,
        ),
      ),
    ]);
    return [...openAlerts.items, ...acknowledgedAlerts.items].sort(
      (left, right) =>
        Date.parse(right.triggeredAtUtc) - Date.parse(left.triggeredAtUtc),
    );
  }

  acknowledgeAlert(alertId: number, acknowledgedBy: string): Promise<void> {
    return firstValueFrom(
      this.http.post<void>(
        `${this.baseUrl}/alerts/${alertId}/acknowledge`,
        { acknowledgedBy },
      ),
    );
  }
}
