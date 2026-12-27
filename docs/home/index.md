← [Documentation home](../README.md)

# Smart home

Agents can read and control a home through [Home Assistant](https://www.home-assistant.io/). The contracts are in `Lari.AI.Core`, the `home.*` tools and their policy in `Lari.AI.Runtime`, the adapter in `Lari.AI.Integrations.HomeAssistant` and the HTTP API in `Lari.AI.Extensions.Web`.

## Registration

```csharp
builder.Services.AddLariSmartHome();
// After the host is built, at start:
await app.Services.RegisterLariHomeToolsAsync();
```

The host provides the secret encryption. Stores are in memory unless a persistence package registered them first (`AddLariMongoHomeStores`). Register an `IHomeActorResolver` before `AddLariSmartHome` to say who is an adult; without one everyone is a guest.

## Safety

- Each user or profile has an allow list of entities, and every entity has a risk class that is checked on each call. An administrator can raise the risk of an entity above its class, not lower it below. A switch asks for confirmation unless an administrator marks it low, and a scene takes the risk of what it sets.
- Medium risk actions need a spoken or typed confirmation; high risk actions need an approval in the console.
- Limits and a loop guard bound how much an agent does, nothing is queued while the home is offline, and every action is recorded in an audit.

## Connecting a home

The API at `api/home` saves and tests the connection, lists the entities, sets grants and limits and reads the history. The routes that change the home need the permission to manage integrations. The access token is stored encrypted and is never returned, and only a home network or `https` address is accepted. A host running in a cluster can refuse its own networks with `HomeOptions.BlockedNetworks`; `HomeOptions.AllowedClusterHosts` lists the exceptions.

When a network rule of the installation lets the host reach only one private address, set `HomeOptions.NetworkAllowedAddress` (`ip:port`, or `*:port`); the screen then warns about an address outside it.

`Lari.AI.Testing.FakeHomeAssistant`, a fake with offline, slow and refused-token switches, tests an integration without a real home. It is not published as a package.

Voice control through a speaker is described in [Alexa](../channels/alexa.md).

## In a conversation

In the web chat a medium risk action is confirmed in the conversation and a high risk one shows an approval card. On a channel the person confirms a medium risk action by writing yes within the confirmation lifetime (`ConfirmationLifetime`), and the question says how long that is; a yes in a voice note does not confirm. What needs the screen stays on the screen.

The **Smart home** screen of Administration connects and tests Home Assistant, chooses the devices of each person or profile (nothing is allowed by default), sets the limits, how long the history is kept and the longest device name an agent sees, and shows the history with the channel each request came from.
