-- Channel message outbox.
-- Agent results are queued here and delivered by a worker; the outbound
-- path never calls the Graph API from the agent runtime.

CREATE TABLE IF NOT EXISTS channel_message_outbox
(
    id                      uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    tenant_id               text NOT NULL,
    conversation_id         uuid NOT NULL,
    channel                 varchar(32) NOT NULL,
    recipient_id            text NOT NULL,
    reply_to_external_id    text,
    message_type            varchar(32) NOT NULL,
    payload                 jsonb NOT NULL,
    status                  varchar(32) NOT NULL,
    provider_message_id     text,
    attempts                integer NOT NULL DEFAULT 0,
    next_attempt_at         timestamptz,
    created_at              timestamptz NOT NULL,
    sent_at                 timestamptz,
    last_error              text
);
