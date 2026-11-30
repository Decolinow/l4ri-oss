# Synthetic runbook: queue backlog

This document is synthetic sample data for the observability showcase. It describes no real system.

## Symptom

The export queue shows a backlog of more than one thousand pending jobs and the oldest job is older than ten minutes.

## First checks

1. Open the queue dashboard and confirm that the consumer count is greater than zero.
2. Check the dead-letter counter. A rising dead-letter counter means a poison message, not a slow consumer.
3. Compare the run duration histogram with yesterday at the same hour.

## Mitigation

Scale the consumer group by two instances and wait five minutes. If the backlog does not shrink, pause the producer and escalate to the on-call engineer of the platform team.
