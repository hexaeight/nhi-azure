// HexaEight NHI on Azure Functions - what `azd up` creates in your subscription.
// One resource group, rg-<environment name>, holding everything (see resources.bicep).
targetScope = 'subscription'

@minLength(1)
@maxLength(60)
@description('Name of this deployment (azd environment). The resource group is rg-<name>.')
param environmentName string

@minLength(1)
@description('Region. It must offer Flex Consumption with .NET 10.')
param location string

@description('Your email. Only you can set this NHI up, and only with this email.')
param ownerEmail string

@allowed([ 'owner', 'users', 'public' ])
@description('owner = only you (2 NHI Credits per 30 days). users = any signed-in person, each seeing only their own data (72 per 30 days). public = an nhi-agent: the agents and people you allow from Glyph after setup (125 per 30 days). Choose the same on the setup page.')
param whoCanUseIt string

@allowed([ 'store', 'keyvault' ])
@description('Where the NHI keeps the seeds of its own self keys: store (its own store) or keyvault (secrets in its Key Vault).')
param policySeed string = 'store'

@description('Origin of the HexaEight setup page. Leave as given.')
param setupOrigin string = 'https://www.hexaeight.com'

var tags = { 'azd-env-name': environmentName }

resource rg 'Microsoft.Resources/resourceGroups@2024-03-01' = {
  name: 'rg-${environmentName}'
  location: location
  tags: tags
}

module nhi 'resources.bicep' = {
  name: 'nhi'
  scope: rg
  params: {
    location: location
    tags: tags
    ownerEmail: ownerEmail
    whoCanUseIt: whoCanUseIt
    policySeed: policySeed
    setupOrigin: setupOrigin
    // Settings your handlers need (infra/app-settings.json).
    handlerSettings: loadJsonContent('app-settings.json')
  }
}

output AZURE_LOCATION string = location
output AZURE_RESOURCE_GROUP string = rg.name
output NHI_APP_NAME string = nhi.outputs.appName
output NHI_ADDRESS string = 'https://${nhi.outputs.hostName}/nhi'
// The setup page itself (no link carrying the address): the owner opens it and pastes the NHI address.
output NHI_SETUP_PAGE string = '${setupOrigin}/nhi/setup/setup.html'
output NHI_PRINCIPAL_ID string = nhi.outputs.principalId
