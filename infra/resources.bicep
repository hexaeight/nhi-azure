// Everything the NHI needs, in one resource group:
//   storage (Functions host, code package, the NHI's sealed store + audit), a VNet, a Flex Consumption Function App
//   joined to it, and a Key Vault that ONLY that network can reach, holding the NHI's signing key (EC P-256) and the
//   key that wraps its store key (RSA). Nothing here bills on its own when idle: no Application Insights, no
//   always-ready instances, small instances, and a hard cap on scale-out.

param location string
param tags object = {}

@description('Your email. Only you can set this NHI up, and only with this email.')
param ownerEmail string

@allowed([ 'owner', 'users', 'public' ])
param whoCanUseIt string

@minValue(1)
@maxValue(40)
@description('Hard cap on scale-out, so a flood of requests cannot turn into a bill.')
param maximumInstances int = 5

@allowed([ 'on', 'off' ])
@description('on = the NHI may deny an abusive IP in this app\'s own access rules (each rule ends within 24 h).')
param ipBlock string = 'on'

param setupOrigin string = 'https://www.hexaeight.com'

@allowed([ 'store', 'keyvault' ])
@description('Where the NHI keeps the seeds of its own self keys (they name a key only this NHI can get): store = its own store; keyvault = secrets in this Key Vault (the app then also gets secrets get + set on it).')
param policySeed string = 'store'

@description('Origin of Glyph, which calls the NHI from the browser.')
param glyphOrigin string = 'https://glyph.hexaeight.com'

@description('Settings for your handlers (name -> value). Names starting NHI_ are reserved.')
param handlerSettings object = {}

@description('azd service name (azure.yaml).')
param serviceName string = 'nhi'

var suffix = uniqueString(resourceGroup().id)
var appName = 'fn-${suffix}'
var planName = 'plan-${suffix}'
var storageName = 'nhist${suffix}'
var vaultName = 'kvnhi${suffix}'
var vnetName = 'vnet-${suffix}'
var deployContainerName = 'app-package'
var dataContainerName = 'data'
var vaultUri = 'https://${vaultName}${environment().suffixes.keyvaultDns}'
var roleBlobDataContributor = 'ba92f5b4-2d11-453d-a403-e96b0029c9fe'
var ipBlockRoleName = guid(resourceGroup().id, appName, 'hexaeight-nhi-ipblock')

resource storage 'Microsoft.Storage/storageAccounts@2023-05-01' = {
  name: storageName
  location: location
  tags: tags
  kind: 'StorageV2'
  sku: { name: 'Standard_LRS' }
  properties: {
    minimumTlsVersion: 'TLS1_2'
    allowBlobPublicAccess: false
    supportsHttpsTrafficOnly: true
  }
}

resource blobs 'Microsoft.Storage/storageAccounts/blobServices@2023-05-01' = {
  parent: storage
  name: 'default'
}

resource deployContainer 'Microsoft.Storage/storageAccounts/blobServices/containers@2023-05-01' = {
  parent: blobs
  name: deployContainerName
  properties: { publicAccess: 'None' }
}

resource dataContainer 'Microsoft.Storage/storageAccounts/blobServices/containers@2023-05-01' = {
  parent: blobs
  name: dataContainerName
  properties: { publicAccess: 'None' }
}

// Replay protection (NHI library 0.3.2): every call claims its one-time number under data/nonce/<hour>/ so that a
// replayed request is refused by every instance. A claim is only needed for minutes; this rule deletes claims older
// than a day (Azure runs lifecycle rules once a day). It touches nothing else in the store.
resource nonceCleanup 'Microsoft.Storage/storageAccounts/managementPolicies@2023-05-01' = {
  parent: storage
  name: 'default'
  properties: {
    policy: {
      rules: [
        {
          name: 'nhi-nonce-cleanup'
          enabled: true
          type: 'Lifecycle'
          definition: {
            filters: { blobTypes: [ 'blockBlob' ], prefixMatch: [ '${dataContainerName}/nonce/' ] }
            actions: { baseBlob: { delete: { daysAfterModificationGreaterThan: 1 } } }
          }
        }
      ]
    }
  }
}

resource vnet 'Microsoft.Network/virtualNetworks@2024-05-01' = {
  name: vnetName
  location: location
  tags: tags
  properties: {
    addressSpace: { addressPrefixes: [ '10.60.0.0/16' ] }
    subnets: [
      {
        name: 'func'
        properties: {
          addressPrefix: '10.60.0.0/24'
          delegations: [ { name: 'flex', properties: { serviceName: 'Microsoft.App/environments' } } ]
          serviceEndpoints: [ { service: 'Microsoft.KeyVault' } ]
        }
      }
    ]
  }
}

resource plan 'Microsoft.Web/serverfarms@2024-04-01' = {
  name: planName
  location: location
  tags: tags
  kind: 'functionapp'
  sku: { tier: 'FlexConsumption', name: 'FC1' }
  properties: { reserved: true }
}

var storageConnection = 'DefaultEndpointsProtocol=https;AccountName=${storage.name};AccountKey=${storage.listKeys().keys[0].value};EndpointSuffix=${environment().suffixes.storage}'

var nhiSettings = [
  { name: 'AzureWebJobsStorage', value: storageConnection }
  { name: 'DEPLOYMENT_STORAGE_CONNECTION_STRING', value: storageConnection }
  { name: 'AzureWebJobsDisableHomepage', value: 'true' }
  { name: 'NHI_STORE', value: 'azureblob:https://${storageName}.blob.${environment().suffixes.storage}/${dataContainerName}' }
  { name: 'NHI_WRAP_KEY', value: '${vaultUri}/keys/nhi-wrap' }
  { name: 'NHI_SIGN_KEY', value: '${vaultUri}/keys/nhi-sign' }
  { name: 'NHI_OWNER', value: toLower(trim(ownerEmail)) }
  { name: 'NHI_REACH', value: whoCanUseIt }
  { name: 'NHI_SETUP_ORIGIN', value: setupOrigin }
  { name: 'NHI_ARM_SITE_ID', value: resourceId('Microsoft.Web/sites', appName) }
  { name: 'NHI_IP_BLOCK', value: ipBlock }
  { name: 'NHI_SEED_VAULT', value: policySeed == 'keyvault' ? vaultUri : '' }
]
var reservedSettings = [ 'AzureWebJobsStorage', 'DEPLOYMENT_STORAGE_CONNECTION_STRING', 'AzureWebJobsDisableHomepage', 'FUNCTIONS_WORKER_RUNTIME', 'FUNCTIONS_EXTENSION_VERSION' ]
var yourSettings = map(
  filter(items(handlerSettings), s => !startsWith(s.key, 'NHI_') && !contains(reservedSettings, s.key)),
  s => { name: s.key, value: string(s.value) })

resource site 'Microsoft.Web/sites@2024-04-01' = {
  name: appName
  location: location
  tags: union(tags, { 'azd-service-name': serviceName })
  kind: 'functionapp,linux'
  identity: { type: 'SystemAssigned' }
  dependsOn: [ deployContainer, dataContainer ]
  properties: {
    serverFarmId: plan.id
    httpsOnly: true
    virtualNetworkSubnetId: vnet.properties.subnets[0].id
    siteConfig: {
      minTlsVersion: '1.2'
      cors: { allowedOrigins: [ setupOrigin, glyphOrigin ] }
      appSettings: concat(nhiSettings, yourSettings)
    }
    functionAppConfig: {
      deployment: {
        storage: {
          type: 'blobContainer'
          value: '${storage.properties.primaryEndpoints.blob}${deployContainerName}'
          authentication: { type: 'StorageAccountConnectionString', storageAccountConnectionStringName: 'DEPLOYMENT_STORAGE_CONNECTION_STRING' }
        }
      }
      scaleAndConcurrency: { maximumInstanceCount: maximumInstances, instanceMemoryMB: 512 }
      runtime: { name: 'dotnet-isolated', version: '10.0' }
    }
  }
}

// The Key Vault: reachable ONLY from the app's subnet (no "trusted services" bypass, so not even Azure's own deployment
// service can reach it). That is why the NHI creates its two keys itself on first start, from inside the subnet:
// nhi-sign (EC P-256) and nhi-wrap (RSA 2048), only if they do not exist, generated inside Key Vault. The app's identity
// may read the keys' public parts, list and create keys, sign, and wrap/unwrap; it cannot export, delete or purge.
resource vault 'Microsoft.KeyVault/vaults@2023-07-01' = {
  name: vaultName
  location: location
  tags: tags
  properties: {
    tenantId: subscription().tenantId
    sku: { family: 'A', name: 'standard' }
    enableRbacAuthorization: false
    accessPolicies: [
      {
        tenantId: subscription().tenantId
        objectId: site.identity.principalId
        permissions: {
          keys: [ 'get', 'list', 'create', 'sign', 'wrapKey', 'unwrapKey' ]
          secrets: policySeed == 'keyvault' ? [ 'get', 'set' ] : []
        }
      }
    ]
    enableSoftDelete: true
    softDeleteRetentionInDays: 7
    publicNetworkAccess: 'Enabled'
    networkAcls: {
      bypass: 'None'
      defaultAction: 'Deny'
      ipRules: []
      virtualNetworkRules: [ { id: vnet.properties.subnets[0].id, ignoreMissingVnetServiceEndpoint: false } ]
    }
  }
}

// The NHI's store: read/write on its own data container only.
resource storeRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: dataContainer
  name: guid(site.id, dataContainerName, roleBlobDataContributor)
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roleBlobDataContributor)
    principalId: site.identity.principalId
    principalType: 'ServicePrincipal'
  }
}

// The IP block: one custom role, assignable in this resource group only, assigned on this app only.
resource ipBlockRole 'Microsoft.Authorization/roleDefinitions@2022-04-01' = if (ipBlock == 'on') {
  name: ipBlockRoleName
  properties: {
    roleName: 'HexaEight NHI IP block ${appName}'
    description: 'Lets a HexaEight NHI add and remove its own nhi-block-* IP deny rules on its Function App (config read/write).'
    type: 'CustomRole'
    permissions: [ { actions: [ 'Microsoft.Web/sites/config/read', 'Microsoft.Web/sites/config/write' ], notActions: [] } ]
    assignableScopes: [ resourceGroup().id ]
  }
}

resource ipBlockAssignment 'Microsoft.Authorization/roleAssignments@2022-04-01' = if (ipBlock == 'on') {
  scope: site
  name: guid(site.id, ipBlockRoleName)
  dependsOn: [ ipBlockRole ]
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', ipBlockRoleName)
    principalId: site.identity.principalId
    principalType: 'ServicePrincipal'
  }
}

output appName string = site.name
output hostName string = site.properties.defaultHostName
output principalId string = site.identity.principalId
