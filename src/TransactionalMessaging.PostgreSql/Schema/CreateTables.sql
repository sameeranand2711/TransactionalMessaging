-- TransactionalMessaging - PostgreSQL Schema
-- Creates both Outbox and Inbox tables with indexes

-- =============================================
-- Transactional Outbox Table
-- =============================================
CREATE TABLE transactional_outbox
(
    message_id VARCHAR(128) NOT NULL,
    message_type VARCHAR(256) NOT NULL,
    message_version VARCHAR(32) NOT NULL,

    payload BYTEA NOT NULL,
    content_type VARCHAR(128) NOT NULL,
    headers JSONB NULL,

    correlation_id VARCHAR(128) NULL,
    causation_id VARCHAR(128) NULL,

    ordering_key VARCHAR(256) NULL,
    ordering_sequence BIGINT NULL,

    state INTEGER NOT NULL, -- 0=Pending, 1=Claimed, 2=Published, 3=DeadLettered
    attempt_count INTEGER NOT NULL DEFAULT 0,
    next_attempt_at TIMESTAMP WITH TIME ZONE NULL,

    claim_token VARCHAR(128) NULL,
    claimed_by VARCHAR(256) NULL,
    claimed_until TIMESTAMP WITH TIME ZONE NULL,

    occurred_at TIMESTAMP WITH TIME ZONE NOT NULL,
    created_at TIMESTAMP WITH TIME ZONE NOT NULL DEFAULT CURRENT_TIMESTAMP,
    published_at TIMESTAMP WITH TIME ZONE NULL,

    last_error_code VARCHAR(128) NULL,
    last_error_summary VARCHAR(2000) NULL,

    CONSTRAINT pk_transactional_outbox PRIMARY KEY (message_id)
);

-- Outbox Indexes
CREATE INDEX ix_transactional_outbox_claim
    ON transactional_outbox (state, next_attempt_at)
    WHERE state = 0;

CREATE INDEX ix_transactional_outbox_expired_claim
    ON transactional_outbox (claimed_until)
    WHERE state = 1;

CREATE INDEX ix_transactional_outbox_cleanup
    ON transactional_outbox (state, published_at)
    WHERE state = 2;

CREATE INDEX ix_transactional_outbox_ordering_key
    ON transactional_outbox (ordering_key, ordering_sequence)
    WHERE ordering_key IS NOT NULL;

-- =============================================
-- Transactional Inbox Table
-- =============================================
CREATE TABLE transactional_inbox
(
    consumer_scope VARCHAR(256) NOT NULL,
    message_id VARCHAR(128) NOT NULL,
    payload_fingerprint VARCHAR(64) NULL,

    state INTEGER NOT NULL, -- 0=Reserved, 1=Completed, 2=Failed
    received_at TIMESTAMP WITH TIME ZONE NOT NULL DEFAULT CURRENT_TIMESTAMP,
    completed_at TIMESTAMP WITH TIME ZONE NULL,
    attempt_count INTEGER NOT NULL DEFAULT 0,
    last_error VARCHAR(2000) NULL,

    CONSTRAINT pk_transactional_inbox PRIMARY KEY (consumer_scope, message_id)
);

-- Inbox Indexes
CREATE INDEX ix_transactional_inbox_cleanup
    ON transactional_inbox (state, completed_at)
    WHERE state = 1;
