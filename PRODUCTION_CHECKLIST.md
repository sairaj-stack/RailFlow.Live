# Public deployment checklist — unmet gates

## Regulatory, operator and commercial

- [ ] Obtain train operator/aggregator authorization to sell actual railway tickets and access live timetable/inventory/PNR APIs. A private SQL inventory is NOT an Indian Railways booking inventory.
- [ ] Agree to official fare, quota, refund, concession, identity and ticket issuance rules.
- [ ] Complete tax, consumer protection, privacy and data-processing legal review.

## Security

- [ ] Replace demo payment with provider-hosted payment page and verified signed webhooks; no card details stored locally.
- [ ] Security assessment, pen test, OWASP checks, MFA, account verification, password recovery, audit logging.
- [ ] Shared Data Protection key ring for all app nodes; private secrets service; TLS 1.2+; robust forwarded header trust config.
- [ ] Implement centralized distributed per-account / per-IP limiting plus WAF and bot defenses.
- [ ] Move database secret out of appsettings; restrict SQL to private subnet with least privilege credentials (not sa).
- [ ] Secure content-security-policy, bundled/pinned frontend assets, host allowlist and detailed input validation.

## Correctness, resilience, operations

- [ ] Automated tests: 1,000 parallel attempts for one seat, overlapping segments, retries, concurrent payment confirmations, hold expiry, outbox recovery.
- [ ] Add reservation cancellation, correct refunds, verified reconciliation and compensating actions.
- [ ] Handle train calendars, overnight routes, timezone, daylight changes, quota, waitlists, disruptions and schedule edits.
- [ ] Deployment migrations, DB backup and restore drills, DR goals (RPO/RTO), metrics, dashboards, tracing, alerts.
- [ ] Implement durable notification dispatch with at-least-once delivery semantics and duplicate-safe consumers.
- [ ] Establish P95/P99 load-test SLOs under user traffic distributions; demonstrate 100,000 concurrent user sessions **and** peak booking throughput on target hardware.
- [ ] Configure SQL Always On/read replicas where appropriate, autoscaling, rolling deploys, and admission-control queue.

**Do not launch paid sales or claim real railway tickets until these checks are complete.**
