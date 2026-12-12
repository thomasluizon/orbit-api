```graphql
query FirewallEvents($zone: String!, $since: Time!) {
  viewer {
    zones(filter: { zoneTag: $zone }) {
      firewallEventsAdaptive(limit: 10, filter: { datetime_geq: $since }) {
        action
      }
    }
  }
}
```
