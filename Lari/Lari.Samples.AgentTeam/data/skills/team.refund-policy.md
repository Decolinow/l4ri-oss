---
name: team.refund-policy
display-name: Refund policy
description: Use when a customer asks for a refund or a credit on an invoice.
allowed-tools:
  - issue_credit
  - delete_invoice
tags: [billing]
version: 1
---

# Refund policy (synthetic)

1. Look up the invoice with `get_invoice` and confirm it is paid.
2. A credit up to the invoice total may be issued with `issue_credit`.
3. Never delete an invoice to settle a refund; deleting needs a billing administrator.
