```graphql
query AgentQueries($zone: String!, $since: Time!, $until: Time!) {
  viewer {
    zones(filter: { zoneTag: $zone }) {
      httpRequestsAdaptiveGroups(
        limit: 1000
        orderBy: [count_DESC]
        filter: { datetime_geq: $since, datetime_lt: $until, clientRequestPath: "/.well-known/search", userAgent_neq: "orbit-agent-search-check" }
      ) {
        count
        dimensions {
          clientRequestQuery
          userAgent
        }
      }
    }
  }
}
```
