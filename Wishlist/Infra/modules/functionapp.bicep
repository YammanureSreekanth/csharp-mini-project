param location string
param environmentName string
param storageAccountName string
param appInsightsConnectionString string
param sqlServerFqdn string
param sqlDatabaseName string
param dotnetVersion string = '10.0'

// ---- Datadog / Vercel demo settings ----
@description('Comma-separated browser origins allowed by the in-app CORS middleware, e.g. https://my-app.vercel.app,http://localhost:3000')
param corsAllowedOrigins string = 'http://localhost:3000'
@description('GET path prefixes callable without X-Api-Key (browser direct path). Writes always need the key.')
param anonymousGetPrefixes string = '/api/customers/,/api/list/,/api/swagger,/api/openapi'
param datadogDirectLogs bool = false
param datadogSite string = 'datadoghq.eu'
param enableFailEndpoint bool = true

resource storage 'Microsoft.Storage/storageAccounts@2023-05-01' existing = {
  name: storageAccountName
}

resource plan 'Microsoft.Web/serverfarms@2023-12-01' = {
  name: 'plan-wishlist-${environmentName}'
  location: location
  kind: 'functionapp'
  sku: { name: 'FC1', tier: 'FlexConsumption' }
  properties: { reserved: true }      // Flex is Linux-only
}

resource app 'Microsoft.Web/sites@2023-12-01' = {
  name: 'func-wishlist-${environmentName}-${uniqueString(resourceGroup().id)}'
  location: location
  kind: 'functionapp,linux'
  identity: { type: 'SystemAssigned' }
  properties: {
    serverFarmId: plan.id
    httpsOnly: true
    functionAppConfig: {
      runtime: { name: 'dotnet-isolated', version: dotnetVersion }
      scaleAndConcurrency: { maximumInstanceCount: 40, instanceMemoryMB: 2048 }
      deployment: {
        storage: {
          type: 'blobContainer'
          value: '${storage.properties.primaryEndpoints.blob}app-package'
          authentication: { type: 'SystemAssignedIdentity' }
        }
      }
    }
    siteConfig: {
      appSettings: [
        { name: 'AzureWebJobsStorage__accountName', value: storage.name }
        { name: 'APPLICATIONINSIGHTS_CONNECTION_STRING', value: appInsightsConnectionString }
        { name: 'SqlConnectionString', value: 'Server=tcp:${sqlServerFqdn},1433;Database=${sqlDatabaseName};Authentication=Active Directory Default;Encrypt=True;' }
        { name: 'Observability__Service', value: 'wishlist-api' }
        { name: 'Observability__Environment', value: environmentName }
        { name: 'ApiKey__AnonymousGetPrefixes', value: anonymousGetPrefixes }
        { name: 'Cors__AllowedOrigins', value: corsAllowedOrigins }
        { name: 'Datadog__DirectLogs__Enabled', value: string(datadogDirectLogs) }
        { name: 'Datadog__Site', value: datadogSite }
        { name: 'Demo__EnableFailEndpoint', value: string(enableFailEndpoint) }
      ]
      // ApiKey__Value and Datadog__ApiKey are NOT here: the wishlist.yml workflow sets them from GitHub secrets.
      // A Bicep redeploy removes them; the next workflow run on main puts them back.
      // The Functions host answers browser preflights itself, so it needs the origins too (exact ones only:
      // it has no single-label wildcard). The worker's CorsMiddleware adds Access-Control-Expose-Headers.
      cors: { allowedOrigins: filter(map(split(corsAllowedOrigins, ','), o => trim(o)), o => !empty(o) && !contains(o, '*')) }
    }
  }
}

// the app's identity must read/write the storage account (no keys anymore)
resource blobOwner 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: storage
  name: guid(storage.id, app.id, 'storage-blob-data-owner')
  properties: {
    principalId: app.identity.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', 'b7e6dc6d-f1e8-4753-8033-0f276bb0955b')
  }
}

output appName string = app.name
output principalId string = app.identity.principalId
