targetScope = 'subscription'

param location string = 'northeurope'
param sqlLocation string = 'swedencentral'
param environmentName string = 'dev'
param sqlAdminLogin string
param sqlAdminObjectId string

@description('Comma-separated browser origins for the in-app CORS policy (your Vercel URLs + localhost).')
param corsAllowedOrigins string = 'http://localhost:3000'
@description('Send Serilog logs straight to Datadog over HTTPS (needs the DatadogApiKey secret).')
param datadogDirectLogs bool = false
@allowed(['datadoghq.eu', 'datadoghq.com', 'us3.datadoghq.com', 'us5.datadoghq.com', 'ap1.datadoghq.com'])
param datadogSite string = 'datadoghq.eu'

var keyVaultName = 'kv-wishlist-${environmentName}-${take(uniqueString(subscription().id, rg.name), 6)}'

resource rg 'Microsoft.Resources/resourceGroups@2024-03-01' = {
  name: 'rg-wishlist-${environmentName}'
  location: location
}

module monitoring 'modules/monitoring.bicep' = {
  name: 'monitoring'
  scope: rg
  params: { location: location, environmentName: environmentName }
}

module storage 'modules/storage.bicep' = {
  name: 'storage'
  scope: rg
  params: { location: location, environmentName: environmentName }
}

module sql 'modules/sql.bicep' = {
  name: 'sql'
  scope: rg
  params: {
    location: sqlLocation
    environmentName: environmentName
    adminLogin: sqlAdminLogin
    adminObjectId: sqlAdminObjectId
  }
}

module functionApp 'modules/functionapp.bicep' = {
  name: 'functionapp'
  scope: rg
  params: {
    location: location
    environmentName: environmentName
    storageAccountName: storage.outputs.name
    appInsightsConnectionString: monitoring.outputs.appInsightsConnectionString
    sqlServerFqdn: sql.outputs.serverFqdn
    sqlDatabaseName: sql.outputs.databaseName
    keyVaultName: keyVaultName
    corsAllowedOrigins: corsAllowedOrigins
    datadogDirectLogs: datadogDirectLogs
    datadogSite: datadogSite
  }
}

module keyVault 'modules/keyvault.bicep' = {
  name: 'keyvault'
  scope: rg
  params: {
    location: location
    name: keyVaultName
    appPrincipalId: functionApp.outputs.principalId
    adminUserObjectId: sqlAdminObjectId
  }
}

output functionAppName string = functionApp.outputs.appName
output functionPrincipalId string = functionApp.outputs.principalId
output keyVaultName string = keyVault.outputs.name
