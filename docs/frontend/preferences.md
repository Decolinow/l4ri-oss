← [Frontend](index.md) · [Documentation home](../README.md)

# Preferences and personal memory

The Preferences page is organised in named sections: an index beside them on a wide screen, one page per section on a phone. Choices are saved as they are made. The source is in [`features/preferences`](../../frontend/packages/web/src/features/preferences/PreferencesPage.tsx).

## Notices

- **In the console:** the counts beside the menu entries (approvals waiting, publications that failed) can be turned off.
- **On WhatsApp:** shown to a person with a connected number. Until the person chooses, only approvals waiting and failed publications are on. Quiet hours are off until the person turns them on or the organization saves its own.

E-mail and Telegram do not send these notices.

## Devices

Account and security lists where the account is signed in: browser and system, partly hidden network address (not a location), and last use. Each other session can be signed out (`GET` and `DELETE /api/auth/sessions`).

## Memory

A person reads, deletes and exports their own memories, and controls what is remembered:

| Choice | Effect |
| --- | --- |
| Pause | Nothing new is remembered and nothing remembered is used. |
| Keep a conversation out (chat menu) | That conversation adds nothing to the memory. At most 500 conversations. |

Neither deletes what was already remembered. The choices are read and changed with `GET` and `PUT /api/lari/memories/choices`. When the assistant is asked to forget something, it asks for approval and the card shows the memory. Administrator access to other people's memories is described in [budgets, memory and identity](../core/budgets-memory-identity.md#memory).

## Access tokens

**Access tokens** creates, lists and revokes the person's own [personal access tokens](../api/index.md#personal-access-tokens-apimetokens). Only
permissions the person holds are offered, the lifetime is 30, 90 or 365 days, and the value is shown once, to be copied. The card is absent on a
server without `/api/me/tokens`. Not yet proven in a running installation.

## Finished video notice

A person with a linked WhatsApp number can turn off the notice that a requested video is ready; it is on until turned off. The host must send the
notice. Not yet proven with a real delivery.
