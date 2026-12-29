import { Injectable, signal } from '@angular/core';
import type {
  AccountInfo,
  PublicClientApplication,
} from '@azure/msal-browser';
import { environment } from '../environments/environment';

@Injectable({ providedIn: 'root' })
export class AuthenticationService {
  private client: PublicClientApplication | null = null;
  readonly account = signal<AccountInfo | null>(null);

  get isConfigured(): boolean {
    return ![
      environment.oidc.authority,
      environment.oidc.clientId,
      environment.oidc.apiScope,
    ].some((value) => !value.trim() || value.includes('YOUR_'));
  }

  async initialize(): Promise<void> {
    if (!this.isConfigured) {
      return;
    }

    await this.getClient();
  }

  async signIn(): Promise<void> {
    if (!this.isConfigured) {
      throw new Error('Configure the Entra authority, SPA client ID, and API scope first.');
    }

    const client = await this.getClient();
    await client.loginRedirect({ scopes: [environment.oidc.apiScope] });
  }

  async signOut(): Promise<void> {
    const client = await this.getClient();
    const account = this.account();
    this.account.set(null);
    await client.logoutRedirect({ account });
  }

  async acquireToken(): Promise<string> {
    if (!this.isConfigured) {
      throw new Error('Entra authentication is not configured.');
    }

    const account = this.account();
    if (!account) {
      throw new Error('Sign in before accessing dashboard data.');
    }

    const client = await this.getClient();
    const result = await client.acquireTokenSilent({
      account,
      scopes: [environment.oidc.apiScope],
    });
    return result.accessToken;
  }

  private async getClient(): Promise<PublicClientApplication> {
    if (this.client) {
      return this.client;
    }

    const { PublicClientApplication } = await import('@azure/msal-browser');
    const client = new PublicClientApplication({
      auth: {
        authority: environment.oidc.authority,
        clientId: environment.oidc.clientId,
        redirectUri: window.location.origin,
      },
      cache: { cacheLocation: 'sessionStorage' },
    });
    await client.initialize();
    const redirectResult = await client.handleRedirectPromise();
    const account =
      redirectResult?.account ??
      client.getActiveAccount() ??
      client.getAllAccounts()[0] ??
      null;
    if (account) {
      client.setActiveAccount(account);
      this.account.set(account);
    }
    this.client = client;
    return client;
  }
}
