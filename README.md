# Odoo Accounting MCP

An [MCP](https://modelcontextprotocol.io) server that lets an AI assistant such as Claude do
bookkeeping work in **Odoo 19 Community** through Odoo's External JSON-2 API: look things up,
prepare drafts, import bank statements, and propose and apply bank reconciliations.

It is built for Tunisian accounting (TND with three decimals, VAT at 0, 7, 13 and 19 %, the
1 TND *timbre fiscal*, the *matricule fiscale*) and written in C# on .NET 10.

- 27 tools: partners, customer invoices, vendor bills, payments, bank statements,
  reconciliation, receivables and payables, trial balance and general ledger.
- Two transports: `stdio` for a local client, Streamable HTTP behind a bearer token for a
  hosted server.
- 450 tests, run against a stubbed Odoo; the Docker image cannot be built with a failing test.

## The safety model

The assistant proposes and a person decides. The server enforces that; it does not rely on the
model behaving.

| Rule | How it is enforced |
|---|---|
| Only known operations reach Odoo | Every call is checked against a fixed allowlist of `model.method` pairs before a request is sent. `action_post`, `unlink` and payment registration are not on it, so they cannot happen even through a bug. `OdooAllowlistTests` guards the list. |
| Documents are drafts | Invoices, bills, credit notes and payments are created as drafts only. A person reviews and posts them in Odoo; each result carries the link. |
| Reconciliation is a dry run first | `odoo_reconcile_bank_lines` returns the exact journal items by default. It acts only with `dryRun: false`, only on the lines listed, and refuses the whole call if one item is invalid. |
| Every write leaves a trace | Writes are logged with the tool, model, method and record ids, never field values. Each created or edited document and each reconciliation gets a note in its Odoo chatter. |
| Secrets stay out of logs and errors | The API key and bearer token are never logged (tested), the token is compared in constant time, and Odoo tracebacks are dropped from error messages. |
| A write is never repeated | Calls to Odoo are not retried: a retried write could run twice. |

## Tools

| Area | Tools |
|---|---|
| Session | `odoo_whoami` |
| Partners | `odoo_search_partners`, `odoo_create_partner` |
| Customer invoices | `odoo_search_customer_invoices`, `odoo_get_customer_invoice`, `odoo_create_draft_invoice`, `odoo_update_draft_invoice`, `odoo_create_draft_credit_note` |
| Vendor bills | `odoo_search_vendor_bills`, `odoo_get_vendor_bill`, `odoo_create_draft_bill`, `odoo_update_draft_bill`, `odoo_attach_document` |
| Payments | `odoo_search_payments`, `odoo_create_draft_payment` |
| Bank statements | `odoo_import_bank_statement`, `odoo_bank_statement_status`, `odoo_search_bank_lines`, `odoo_set_bank_line_partner` |
| Reconciliation | `odoo_propose_reconciliations`, `odoo_reconcile_bank_lines` |
| Receivables and payables | `odoo_list_unpaid_invoices`, `odoo_partner_balance`, `odoo_aged_receivables`, `odoo_aged_payables` |
| Reports | `odoo_trial_balance`, `odoo_general_ledger` |

A typical flow, from a supplier's PDF to a bill: the assistant reads the PDF, checks the supplier
with `odoo_search_partners` (creating it if needed), records the bill with
`odoo_create_draft_bill`, uploads the PDF and attaches it with `odoo_attach_document`. The bill
waits in Odoo as a draft, with its document, for a person to post.

## Requirements

- .NET 10 SDK to build, or Docker.
- Odoo 19 Community with the Accounting app, and an API key for a dedicated Odoo user. Give that
  user only the access rights the tools need.
- A fixed 1 TND tax for the timbre fiscal (sale and purchase) and the VAT rates configured as
  percentage taxes. The server looks them up; it holds no tax ids.
- For `odoo_reconcile_bank_lines`: the OCA module `account_reconcile_oca`. Proposals work
  without it.

"Today" (due dates, default payment date) is today in Tunis, UTC+1.

## Configuration

Everything is read from environment variables at startup.

| Variable | Required | Meaning |
|---|---|---|
| `ODOO_URL` | yes | Base URL of Odoo, e.g. `https://odoo.example.com` |
| `ODOO_API_KEY` | yes | API key of the Odoo user the server acts as |
| `ODOO_DB` | no | Database name; sent as `X-Odoo-Database`. Omit to let Odoo's dbfilter decide |
| `ODOO_PUBLIC_URL` | no | Base of the Odoo links returned in results; defaults to `ODOO_URL` |
| `ODOO_MCP_RECONCILIATION_CONFIG` | no | The company's reconciliation configuration: a JSON file path, or the JSON itself (see below) |
| `MCP_TRANSPORT` | no | `stdio` (default) or `http` |
| `MCP_BEARER_TOKEN` | in `http` mode | Token clients send as `Authorization: Bearer …`; at least 32 characters |

The server refuses to start, with a message naming the variable, when a required one is missing
or invalid. [`.env.example`](.env.example) lists them all.

### Creating the API key

1. Log in to Odoo as the dedicated user.
2. Preferences → Account Security → New API Key. Give it a description and a duration.
3. Copy the key: Odoo shows it once.

Odoo caps a key's lifetime at three months. When it expires, every tool fails with
"Odoo rejected the API key (HTTP 401): rotate ODOO_API_KEY": create a new key, update the
configuration, then delete the old key in Odoo.

## Running it locally with Claude Code

Build once into a folder (not `dotnet run`: its build output would go to stdout, which carries
the MCP protocol):

```bash
dotnet build src/OdooMcp -c Release -o ~/.local/share/odoo-accounting-mcp
```

Register it in your user configuration, so the key stays out of any repository:

```bash
claude mcp add odoo-accounting --scope user \
  -e ODOO_URL=https://odoo.example.com -e ODOO_API_KEY=<key> \
  -- dotnet ~/.local/share/odoo-accounting-mcp/OdooMcp.dll
```

Then ask Claude to run `odoo_whoami` to confirm the connection.

## Running it as a hosted server

```bash
docker build -t odoo-accounting-mcp .
docker run --rm -p 127.0.0.1:8080:8080 --env-file .env odoo-accounting-mcp
```

The image runs in `http` mode and serves:

| Path | What |
|---|---|
| `/mcp` | Streamable HTTP, stateless; needs the bearer token |
| `/uploads` | `POST` a PDF for a later tool call; needs the bearer token |
| `/health` | Answers `ok`, no token |

The server speaks plain HTTP and expects a reverse proxy that terminates TLS in front of it. Do
not publish its port directly.

Connect Claude Code to it (user scope, so the token stays out of any repository):

```bash
claude mcp add --transport http odoo-accounting https://mcp.example.com/mcp \
  --scope user --header "Authorization: Bearer <MCP_BEARER_TOKEN>"
```

Generate a token with `openssl rand -base64 48`. To rotate it, replace `MCP_BEARER_TOKEN`,
restart the server and update every client: requests with the old token get 401 at once.

### Uploading a document

Files go to the hosted server over HTTP, not through a tool argument; a tool then uses the
returned `uploadId`, valid for one hour:

```bash
curl -s -H "Authorization: Bearer $ODOO_MCP_TOKEN" -F "file=@facture.pdf" https://mcp.example.com/uploads
# {"uploadId":"06a8...","fileName":"facture.pdf","size":35210,"expiresAt":"..."}
```

PDF only, at most 10 MB; anything else gets 415 or 413. Keep the token in an environment
variable so it never appears in a command or a transcript. Only the upload id and size are
logged; uploads live in memory and a restart drops them.

## Reconciliation configuration

The reconciliation rules are generic. What is specific to a company stays out of the repository,
in a JSON file named by `ODOO_MCP_RECONCILIATION_CONFIG`:
[`reconciliation.example.json`](reconciliation.example.json) documents every key. Copy it to
`reconciliation.json`, which is gitignored and excluded from the Docker build context.

| Layer | Where | What |
|---|---|---|
| Rules | the code | payments first, combinations, write-offs, withholding, transfers, card FX, fee splitting |
| Bank profile | the code (`BankProfile`) | how a bank writes statements: label patterns, reference formats, card payment labels. Only `none` ships; you add your bank's |
| Company | `reconciliation.json` | bank profile name, prepaid card journals, account codes, card merchant aliases, tolerances |
| Odoo | the company's settings | journals' IBANs, FX gain and loss accounts, internal transfer account, journal currencies |

No bank's profile ships with the code. To add yours, define a `BankProfile` and register it in
`BankProfile.BuiltIn`; `tests/OdooMcp.Tests/Support/SampleBankProfile.cs` is a complete example.
Until then no line is classified by its label (fees, VAT, cash withdrawals, card payments);
matching against payments, open documents and transfers does not need a profile.

Without the variable the server still starts: no bank profile, no merchant aliases, the chart's
usual account families, and tax, withholding and write-off accounts reported as "not configured"
in proposals. An invalid file stops the server at startup with a message naming the variable.

Every proposal carries its evidence, a confidence (high, medium, low) and an `apply` item to
pass to `odoo_reconcile_bank_lines`.

## Development

```bash
dotnet build OdooMcp.slnx
dotnet test OdooMcp.slnx
```

Tests that need a company's real data go in `tests/OdooMcp.Tests/Local/`, which is gitignored;
they run with the suite when present. The fixtures in the repository use made-up customers and
account numbers.

| Folder | What |
|---|---|
| `src/OdooMcp/Odoo` | The JSON-2 client, the allowlist, error mapping |
| `src/OdooMcp/Hosting` | stdio and HTTP hosts, bearer check, upload endpoint |
| `src/OdooMcp/Invoices`, `Partners`, `Receivables`, `Reports` | Services and their MCP tools |
| `src/OdooMcp/Payments` | Draft payments, statement import, reconciliation rules and bank profiles |
| `tests/OdooMcp.Tests` | Unit tests and in-process MCP tests over a stubbed Odoo |

## Status

The server runs in production against a live Odoo 19 Community instance. It was developed in a
private repository and is published here as a snapshot, so this history starts at the
extraction. Identifiers such as `OMCP-04` in comments and test names are the numbers of the
user stories each piece was built from.

## Licence

[MIT](LICENSE).
