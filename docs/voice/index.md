← [Documentation home](../README.md)

# Voice

The console and hosts can take recorded audio, speak replies and hold a conversation by voice. `AddLariVoice` registers the three together. The host also registers the run hub, the tenant-aware providers and at least one speech engine, and `MapLariWebApiEndpoints` maps the voice hub. Register the user media store before `AddLariVoice` when recorded audio is to be kept; without it the audio is transcribed and discarded.

The routes are under `api/lari/voice`: transcriptions, speech, limits, consent and user preferences, plus the installation settings, which need the permission to configure the system. On the Voice screen of Administration an administrator sees where audio is processed, chooses the engines and sets the limits and how long recorded audio is kept.

## Voice in the chat

A person records a message with the microphone, corrects the transcript before sending it, hears the recording and reads an answer with **Listen**. A spoken message stays marked as spoken in the history, so sending it again or editing it never counts as typed. **Conversation mode** (`AddLariVoiceConversation`, hub `/hubs/lari/voice`) takes microphone audio, returns partial and final transcripts, reads the reply aloud sentence by sentence while it streams and can be interrupted. `UseLariWebApi` already maps the hub; do not map it a second time.

On a channel a voice note is transcribed and answered; a person who turns on audio replies also receives the answer as audio.

**Audio never approves anything.** A spoken yes or code is refused with a notice that it has to be written or decided on screen, also in conversation mode.

A spoken message is answered with a short reply meant to be heard, with any detail still written in the conversation. The instruction is added to that
turn only, not to the system prompt, and a delegated child run does not receive it.

## Limits

Each organization sets these under `api/lari/voice/settings`; audio over a limit is refused whole, with the number.

| Limit | Default | Range |
| --- | --- | --- |
| Recorded message | 120 s, 10 MB | 10 to 600 s, 1 to 25 MB |
| Utterance in conversation mode | 60 s | 10 to 180 s |
| Silence that ends an utterance | 600 ms | 300 to 2000 ms |
| Minutes per person per day, heard and spoken | 60 | 0 to 600 |
| Characters of one reply that are spoken | 3000 | 200 to 20000 |
| Days recorded audio is kept | 7 | 0 to 30 |
| Conversation session and idle time | 30 min, 120 s | 5 to 120 min, 30 to 600 s |
| Voice note from a channel | 300 s | 10 to 900 s |


The daily counts turn over at midnight in America/Sao_Paulo, like the spending caps. The Voice screen of Administration shows the minutes each person
used today (`usageToday.byPerson` in the settings answer, which needs the permission to configure the system).

## Local speech

`Lari.AI.Providers.LocalSpeech` (module `local-speech`, registered with `AddLocalSpeech`) does transcription, live transcription and text to speech on your own voice service, which the package does not include. The default address is `http://localhost:9120` and the default voice `pf_dora` (Brazilian Portuguese).

The service is only reached on a loopback or private address. The operator lists accepted hosts in `Lari:Providers:LocalSpeech:AllowedBaseHosts` (by default loopback and `voice-realtime`) and can set `TokenFile`, a file holding the bearer token of the service; a tenant cannot widen this policy.

For local synthesis with voice cloning see [VoiceStudio](../providers/voicestudio.md); for speakers at home see [Alexa](../channels/alexa.md).
