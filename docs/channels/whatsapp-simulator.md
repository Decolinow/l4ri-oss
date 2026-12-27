← [WhatsApp channel](whatsapp.md) · [Documentation home](../README.md)

# WhatsApp simulator

`Lari.AI.Channels.WhatsApp.Simulator` tries the whole channel without a Meta account. Fake phones send signed webhooks to the real endpoint, a simulated Graph API accepts the answers and returns delivery statuses, and nothing leaves the server. Every message is labelled simulated, and its spend is kept apart from real spend.

## Turn it on

```csharp
builder.Services.AddWhatsApp(builder.Configuration);
builder.Services.AddWhatsAppSimulator();   // after AddWhatsApp

var app = builder.Build();
app.MapWhatsAppWebhooks();
app.MapWhatsAppSimulator();
```

Set `Modules:whatsapp:Mode=simulator`. No Meta secret is needed: the simulator replaces them with random values of the process. The routes under `/api/admin/channels/whatsapp/simulator` and the console tab need the permission `lari.channels.simulate`. Saving the Meta mode on the Connection tab turns the simulator off.

To require linked numbers, the host also calls `AddLariChannelLinkVerification`; to approve by reply, `AddLariChannelApprovals` with its tools.

## Try it on screen

You need an administrator who manages users and has the permission to simulate. Screen names are shown as in the Portuguese console.

1. Open **WhatsApp**, tab **Simulador**. Create a phone and note its number (`+55 00 ...`); later it is shown masked.
2. Tab **Números**: **Autorizar número**, choose the person and type that number.
3. The number works at once, without confirmation. Back on the **Simulador** tab, write `oi` from the phone. Lari answers, and the message turns delivered and read.
4. Ask for something that needs approval, for example a CRM reminder, and press **Aprovar**.

For a medium-risk action the person first sets up the authenticator, then sends its code after **Aprovar**.

## What to expect

| Try | Result |
| --- | --- |
| Low-risk action | The button decides; the answer of the resumed run comes back |
| Medium-risk action | The button, then the authenticator code |
| High-risk action (publish, pay, delete, privileged) | Only a notice with the console address |
| **Escrever de um número desconhecido** | No answer; counted on the console |
| **Enviar com assinatura errada** | Refused (401) |
| **Repetir o último webhook** | Ignored |
| **Enviar mensagem antiga (2 h)** | Cannot decide an approval |
| **Avançar o relógio 25 h** | Answers wait until the phone writes again; no paid template is sent |
| Monthly ceiling reached | Paid answers are held |
| `PARAR` | The number leaves |

The simulator keeps phones, conversations and its clock in memory, per process. A restart clears them, and with several replicas each one has its own.

## Move to a real number

The owner's steps:

1. Create the Meta app and use Meta's test number first, then a new number used only for Lari.
2. Publish `/webhooks/whatsapp` on HTTPS, and exclude that path from any human challenge of the proxy.
3. On the **Conexão** tab, fill in the Meta data and save the Meta mode.
4. Authorize the numbers again: the links made in the simulator belong to the simulated number.

See [Manual webhook check](whatsapp.md#manual-webhook-check) before real traffic.

## Automated tests

`Lari.AI.Channels.WhatsApp.Simulator.Tests` runs offline. `WhatsAppEndToEndTests` covers linking, conversation, approval by risk, unknown numbers, forged, old and repeated webhooks, the closed window and the monthly ceiling.
