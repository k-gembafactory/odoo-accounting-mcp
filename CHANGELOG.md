# Changelog

## 0.1.0

First public release.

- Session, partners, customer invoices, vendor bills and credit notes: search, read, and
  prepare or edit drafts.
- Draft payments, bank statement import and statement status.
- Bank reconciliation: proposals with evidence and confidence, and
  `odoo_reconcile_bank_lines` through OCA `account_reconcile_oca`, a dry run by default.
- Receivables and payables: unpaid invoices, partner balance, aged receivables and payables.
- Trial balance and general ledger.
- `stdio` and Streamable HTTP transports; a PDF upload endpoint on the hosted server.
- Company reconciliation configuration outside the repository
  (`ODOO_MCP_RECONCILIATION_CONFIG`), and bank profiles defined in code.
