-- WhatsApp webhook inbox.
-- The webhook persists the raw payload here before returning 200; the unique
-- payload hash deduplicates byte-identical Meta retries.

CREATE TABLE IF NOT EXISTS whatsapp_webhook_inbox
(
    id              uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    payload_hash    bytea NOT NULL,
    signature       text NOT NULL,
    payload         jsonb NOT NULL,
    received_at     timestamptz NOT NULL,
    processing_at   timestamptz,
    processed_at    timestamptz,
    attempts        integer NOT NULL DEFAULT 0,
    last_error      text,

    CONSTRAINT uq_whatsapp_webhook_payload_hash
        UNIQUE (payload_hash)
);
