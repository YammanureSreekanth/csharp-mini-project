// Key Vault for the API key and the Datadog API key. Secret VALUES are never in Bicep:
// set them with `az keyvault secret set` (see README). RBAC mode, no access policies.
param location string
param name string
@description('Object id of the Function App managed identity (gets Key Vault Secrets User).')
param appPrincipalId string
@description('Object id of the human who sets the secrets (gets Key Vault Secrets Officer). Empty = skip.')
param adminUserObjectId string = ''

resource kv 'Microsoft.KeyVault/vaults@2023-07-01' = {
  name: name
  location: location
  properties: {
    tenantId: subscription().tenantId
    sku: { family: 'A', name: 'standard' }
    enableRbacAuthorization: true
    enableSoftDelete: true
    softDeleteRetentionInDays: 7
    publicNetworkAccess: 'Enabled'
  }
}

var secretsUser = '4633458b-17de-408a-b874-0445c86b69e6'
var secretsOfficer = 'b86a8fe4-44ce-4948-aee5-eccb2c155cd7'

resource appCanRead 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: kv
  name: guid(kv.id, appPrincipalId, secretsUser)
  properties: {
    principalId: appPrincipalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', secretsUser)
  }
}

resource humanCanWrite 'Microsoft.Authorization/roleAssignments@2022-04-01' = if (!empty(adminUserObjectId)) {
  scope: kv
  name: guid(kv.id, adminUserObjectId, secretsOfficer)
  properties: {
    principalId: adminUserObjectId
    principalType: 'User'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', secretsOfficer)
  }
}

output name string = kv.name
output id string = kv.id
