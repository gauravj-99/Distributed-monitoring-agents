import { Injectable } from '@angular/core';
import {
  HubConnection,
  HubConnectionBuilder,
  HubConnectionState,
} from '@microsoft/signalr';
import { Subject } from 'rxjs';
import { environment } from '../environments/environment';
import {
  AlertLifecycleEvent,
  ServerRealtimeStatus,
  TelemetrySample,
} from './dashboard.models';
import { AuthenticationService } from './authentication.service';

@Injectable({ providedIn: 'root' })
export class MonitoringSignalRService {
  private connection: HubConnection | null = null;
  private subscribedServerId: string | null = null;

  readonly metricsReceived = new Subject<TelemetrySample>();
  readonly statusReceived = new Subject<ServerRealtimeStatus>();
  readonly alertReceived = new Subject<AlertLifecycleEvent>();
  readonly alertResolved = new Subject<AlertLifecycleEvent>();

  constructor(private readonly authentication: AuthenticationService) {}

  async subscribeToServer(serverId: string): Promise<void> {
    const connection = this.getConnection();
    if (connection.state === HubConnectionState.Disconnected) {
      await connection.start();
    }

    if (this.subscribedServerId && this.subscribedServerId !== serverId) {
      await connection.invoke('UnsubscribeFromServer', this.subscribedServerId);
      this.subscribedServerId = null;
    }

    if (this.subscribedServerId !== serverId) {
      await connection.invoke('SubscribeToServer', serverId);
      this.subscribedServerId = serverId;
    }
  }

  async stop(): Promise<void> {
    if (this.connection) {
      await this.connection.stop();
      this.connection = null;
      this.subscribedServerId = null;
    }
  }

  private getConnection(): HubConnection {
    if (this.connection) {
      return this.connection;
    }

    const connection = new HubConnectionBuilder()
      .withUrl(environment.hubUrl, {
        accessTokenFactory: () => this.authentication.acquireToken(),
      })
      .withAutomaticReconnect()
      .build();
    connection.on('ReceiveServerMetrics', (payload: TelemetrySample) =>
      this.metricsReceived.next(payload),
    );
    connection.on('ReceiveServerStatus', (payload: ServerRealtimeStatus) =>
      this.statusReceived.next(payload),
    );
    connection.on('ReceiveAlert', (payload: AlertLifecycleEvent) =>
      this.alertReceived.next(payload),
    );
    connection.on('ResolveAlert', (payload: AlertLifecycleEvent) =>
      this.alertResolved.next(payload),
    );
    connection.onreconnected(async () => {
      if (this.subscribedServerId) {
        await connection.invoke('SubscribeToServer', this.subscribedServerId);
      }
    });
    this.connection = connection;
    return connection;
  }
}
