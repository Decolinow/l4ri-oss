← [Channel packages](index.md)

# Alexa

`Lari.AI.Channels.Alexa` answers an Alexa custom skill by voice (module `alexa`). It is off by default.

```csharp
builder.Services.AddAlexaSkill();

var app = builder.Build();
app.MapAlexaSkill(); // POST /api/channels/alexa
```

## Settings

| Key under `Modules:alexa` | Meaning |
| --- | --- |
| `Enabled` | Turns the channel on. The route answers 404 while it is off or has no tenant. |
| `SkillId` | Requests of any other skill are refused. An identifier saved on screen takes precedence. |
| `TenantId` | The tenant the skill serves. |
| `RouterAgentId` | The agent that answers a linked person; without it nothing runs. |
| `VisitorAgentId` | The agent that answers an unrecognized voice; without it visitors are refused. |

## Behaviour and safety

- Every request is verified by its signature before anything is read. Replayed requests are remembered in the memory of each replica.
- People link their voice with a code from the console and can revoke linked devices. An unknown voice is a visitor. Account linking also needs the account-linking server of the host.
- A spoken answer never approves an action. High risk actions stay in the console, and a recognized voice never uses role-reserved tools or administrator powers.
- An agent is only called when it has its own money limit, which also counts what the agents it delegates to spend.
- A linked person who turns a granted low risk [home](../home/index.md) device on or off by its exact name is answered without calling a model, when the agent has that tool and no tool policy blocks or gates it.

`Lari.AI.Testing.AlexaSimulator` builds signed requests, valid and invalid, to test the endpoint.
