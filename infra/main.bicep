// IPL Franchise Store: Azure infrastructure.
// Cosmos DB (Session, autoscale, keys disabled) + Container Apps (web external, API internal) + ACR + App Insights.
// The API reaches Cosmos and ACR with one user-assigned managed identity, so no secret exists anywhere.
//
//   az deployment group create -g <rg> -f infra/main.bicep -p environmentName=dev deployApps=false   # infra only
//   az deployment group create -g <rg> -f infra/main.bicep -p environmentName=dev deployApps=true imageTag=<sha> \
//       entraAuthority=<authority> entraAudience=<audience>

targetScope = 'resourceGroup'

@description('Short environment name, used in resource names.')
@allowed(['dev', 'prod'])
param environmentName string = 'dev'

param location string = resourceGroup().location

@description('false = shared infrastructure only (first run, before images exist in ACR).')
param deployApps bool = false

@description('Image tag to deploy (the git commit SHA in CI).')
param imageTag string = 'latest'

@description('Entra ID / External ID authority, e.g. https://<tenant>.ciamlogin.com/<tenant-id>/v2.0')
param entraAuthority string = ''

@description('Audience (application ID URI or client id) the API accepts in tokens.')
param entraAudience string = ''

@description('Max autoscale RU/s per container. Autoscale floor is 10% of this.')
param cosmosMaxThroughput int = environmentName == 'prod' ? 4000 : 1000

var suffix = uniqueString(resourceGroup().id, environmentName)
var tags = { app: 'ipl-store', env: environmentName }
var isProd = environmentName == 'prod'

// ---------- Monitoring ----------
resource logs 'Microsoft.OperationalInsights/workspaces@2023-09-01' = {
  name: 'log-ipl-${environmentName}-${suffix}'
  location: location
  tags: tags
  properties: {
    sku: { name: 'PerGB2018' }
    retentionInDays: 30
  }
}

resource appInsights 'Microsoft.Insights/components@2020-02-02' = {
  name: 'appi-ipl-${environmentName}-${suffix}'
  location: location
  tags: tags
  kind: 'web'
  properties: {
    Application_Type: 'web'
    WorkspaceResourceId: logs.id
  }
}

// ---------- Identity ----------
resource apiIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: 'id-ipl-api-${environmentName}'
  location: location
  tags: tags
}

// ---------- Container registry ----------
resource acr 'Microsoft.ContainerRegistry/registries@2023-07-01' = {
  name: 'acripl${environmentName}${suffix}'
  location: location
  tags: tags
  sku: { name: isProd ? 'Standard' : 'Basic' }
  properties: {
    adminUserEnabled: false // pulls use the managed identity
  }
}

var acrPullRoleId = subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '7f951dda-4ed3-4680-a7ca-43fe172d538d')

resource acrPull 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(acr.id, apiIdentity.id, acrPullRoleId)
  scope: acr
  properties: {
    roleDefinitionId: acrPullRoleId
    principalId: apiIdentity.properties.principalId
    principalType: 'ServicePrincipal'
  }
}

// ---------- Cosmos DB ----------
resource cosmos 'Microsoft.DocumentDB/databaseAccounts@2024-11-15' = {
  name: 'cosmos-ipl-${environmentName}-${suffix}'
  location: location
  tags: tags
  kind: 'GlobalDocumentDB'
  properties: {
    databaseAccountOfferType: 'Standard'
    // Session: read-your-own-writes for each shopper. Stock correctness relies on ETag preconditions, not on consistency level.
    consistencyPolicy: { defaultConsistencyLevel: 'Session' }
    locations: [
      { locationName: location, failoverPriority: 0, isZoneRedundant: isProd }
    ]
    disableLocalAuth: true // no account keys: Entra ID (managed identity) only
    minimalTlsVersion: 'Tls12'
    backupPolicy: {
      type: 'Continuous'
      continuousModeProperties: { tier: isProd ? 'Continuous30Days' : 'Continuous7Days' }
    }
  }
}

resource db 'Microsoft.DocumentDB/databaseAccounts/sqlDatabases@2024-11-15' = {
  parent: cosmos
  name: 'IPLStore'
  properties: { resource: { id: 'IPLStore' } }
}

// Products, audit, checkout records. One partition per store so a checkout's stock changes commit in one batch.
resource catalog 'Microsoft.DocumentDB/databaseAccounts/sqlDatabases/containers@2024-11-15' = {
  parent: db
  name: 'catalog'
  properties: {
    resource: {
      id: 'catalog'
      partitionKey: { paths: ['/storeId'], kind: 'Hash' }
      defaultTtl: -1 // TTL on, per-item opt-in (completed checkout records expire)
      indexingPolicy: {
        indexingMode: 'consistent'
        includedPaths: [{ path: '/*' }]
        excludedPaths: [{ path: '/"_etag"/?' }, { path: '/order/*' }]
        compositeIndexes: [
          [{ path: '/createdAtUtc', order: 'ascending' }, { path: '/id', order: 'ascending' }]
          [{ path: '/createdAtUtc', order: 'descending' }, { path: '/id', order: 'descending' }]
        ]
      }
    }
    options: { autoscaleSettings: { maxThroughput: cosmosMaxThroughput } }
  }
}

// Cart + idempotency records per shopper. Point reads only, so nothing is indexed (cheaper writes).
resource carts 'Microsoft.DocumentDB/databaseAccounts/sqlDatabases/containers@2024-11-15' = {
  parent: db
  name: 'carts'
  properties: {
    resource: {
      id: 'carts'
      partitionKey: { paths: ['/userId'], kind: 'Hash' }
      defaultTtl: -1 // idempotency records expire after 24 h
      indexingPolicy: {
        indexingMode: 'consistent'
        includedPaths: []
        excludedPaths: [{ path: '/*' }]
      }
    }
    options: { autoscaleSettings: { maxThroughput: cosmosMaxThroughput } }
  }
}

// Orders per shopper: order history is a single-partition query.
resource orders 'Microsoft.DocumentDB/databaseAccounts/sqlDatabases/containers@2024-11-15' = {
  parent: db
  name: 'orders'
  properties: {
    resource: {
      id: 'orders'
      partitionKey: { paths: ['/userId'], kind: 'Hash' }
      indexingPolicy: {
        indexingMode: 'consistent'
        includedPaths: [{ path: '/type/?' }, { path: '/createdAtUtc/?' }]
        excludedPaths: [{ path: '/*' }]
        compositeIndexes: [
          [{ path: '/createdAtUtc', order: 'descending' }, { path: '/id', order: 'descending' }]
        ]
      }
    }
    options: { autoscaleSettings: { maxThroughput: cosmosMaxThroughput } }
  }
}

// Built-in "Cosmos DB Built-in Data Contributor" (data plane: read/write items, no account management).
resource cosmosDataContributor 'Microsoft.DocumentDB/databaseAccounts/sqlRoleAssignments@2024-11-15' = {
  parent: cosmos
  name: guid(cosmos.id, apiIdentity.id, 'data-contributor')
  properties: {
    roleDefinitionId: '${cosmos.id}/sqlRoleDefinitions/00000000-0000-0000-0000-000000000002'
    principalId: apiIdentity.properties.principalId
    scope: '${cosmos.id}/dbs/IPLStore'
  }
}

// ---------- Container Apps ----------
resource appsEnv 'Microsoft.App/managedEnvironments@2024-03-01' = {
  name: 'cae-ipl-${environmentName}-${suffix}'
  location: location
  tags: tags
  properties: {
    appLogsConfiguration: {
      destination: 'log-analytics'
      logAnalyticsConfiguration: {
        customerId: logs.properties.customerId
        sharedKey: logs.listKeys().primarySharedKey
      }
    }
    zoneRedundant: false
  }
}

var apiName = 'ipl-api-${environmentName}'
var webName = 'ipl-web-${environmentName}'

resource api 'Microsoft.App/containerApps@2024-03-01' = if (deployApps) {
  name: apiName
  location: location
  tags: tags
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: { '${apiIdentity.id}': {} }
  }
  properties: {
    managedEnvironmentId: appsEnv.id
    configuration: {
      activeRevisionsMode: 'Single'
      ingress: {
        external: false // only reachable from the web tier inside the environment
        targetPort: 8080
        transport: 'http'
      }
      registries: [{ server: acr.properties.loginServer, identity: apiIdentity.id }]
    }
    template: {
      containers: [
        {
          name: 'api'
          image: '${acr.properties.loginServer}/ipl-store-api:${imageTag}'
          resources: { cpu: json('0.5'), memory: '1Gi' }
          env: [
            { name: 'ASPNETCORE_ENVIRONMENT', value: 'Production' }
            { name: 'Storage__Provider', value: 'Cosmos' }
            { name: 'Cosmos__Endpoint', value: cosmos.properties.documentEndpoint }
            { name: 'Cosmos__UseManagedIdentity', value: 'true' }
            { name: 'Cosmos__ManagedIdentityClientId', value: apiIdentity.properties.clientId }
            { name: 'Cosmos__PreferredRegions', value: location }
            { name: 'Auth__Mode', value: 'Jwt' }
            { name: 'Auth__Jwt__Authority', value: entraAuthority }
            { name: 'Auth__Jwt__Audience', value: entraAudience }
            { name: 'Network__TrustForwardedHeaders', value: 'true' }
            { name: 'APPLICATIONINSIGHTS_CONNECTION_STRING', value: appInsights.properties.ConnectionString }
          ]
          probes: [
            { type: 'Liveness', httpGet: { path: '/health/live', port: 8080 }, periodSeconds: 10 }
            { type: 'Readiness', httpGet: { path: '/health/ready', port: 8080 }, periodSeconds: 10, failureThreshold: 3 }
          ]
        }
      ]
      scale: {
        minReplicas: isProd ? 2 : 1
        maxReplicas: isProd ? 10 : 3
        rules: [{ name: 'http', http: { metadata: { concurrentRequests: '50' } } }]
      }
    }
  }
  dependsOn: [acrPull, cosmosDataContributor, catalog, carts, orders]
}

resource web 'Microsoft.App/containerApps@2024-03-01' = if (deployApps) {
  name: webName
  location: location
  tags: tags
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: { '${apiIdentity.id}': {} } // reused only to pull from ACR
  }
  properties: {
    managedEnvironmentId: appsEnv.id
    configuration: {
      activeRevisionsMode: 'Single'
      ingress: {
        external: true
        targetPort: 8080
        transport: 'http'
        allowInsecure: false
      }
      registries: [{ server: acr.properties.loginServer, identity: apiIdentity.id }]
    }
    template: {
      containers: [
        {
          name: 'web'
          image: '${acr.properties.loginServer}/ipl-store-web:${imageTag}'
          resources: { cpu: json('0.25'), memory: '0.5Gi' }
          env: [
            { name: 'API_UPSTREAM', value: 'http://${apiName}' } // internal app-to-app call
          ]
          probes: [
            { type: 'Liveness', httpGet: { path: '/healthz', port: 8080 }, periodSeconds: 10 }
          ]
        }
      ]
      scale: {
        minReplicas: 1
        maxReplicas: isProd ? 5 : 2
        rules: [{ name: 'http', http: { metadata: { concurrentRequests: '100' } } }]
      }
    }
  }
  dependsOn: [acrPull, api]
}

output acrName string = acr.name
output cosmosEndpoint string = cosmos.properties.documentEndpoint
output webUrl string = deployApps ? 'https://${web!.properties.configuration.ingress.fqdn}' : ''
