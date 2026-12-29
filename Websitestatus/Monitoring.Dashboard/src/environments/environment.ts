export const environment = {
  apiBaseUrl: 'https://localhost:7443/api/v1',
  hubUrl: 'https://localhost:7443/hubs/monitoring',
  oidc: {
    authority: 'https://login.microsoftonline.com/YOUR_TENANT_ID',
    clientId: 'YOUR_SPA_CLIENT_ID',
    apiScope: 'api://YOUR_API_CLIENT_ID/access_as_user',
  },
};
