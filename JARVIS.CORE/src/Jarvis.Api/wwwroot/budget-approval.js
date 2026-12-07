// ADR 0067: the owner approves (or revokes) this production month's AI ceiling above £100, at most £200, from the browser. Core checks
// every rule (owner elevation, month, policy hash, revision, amount, expiry, typed phrase); the browser only gathers the owner's input.
// Text enters the DOM through textContent only, nothing is kept in browser storage, and nothing is ever approved automatically.
export const ApprovePhrase = 'APPROVE MONTHLY AI CEILING', RevokePhrase = 'REVOKE AI CEILING APPROVAL';

// The first instant of the next UTC month after `month` (YYYY-MM): the bound Core accepts. The local time zone is never used.
export function monthEnd(month) {
  const match = /^(\d{4})-(\d{2})$/.exec(String(month ?? ''));
  const year = match ? Number(match[1]) : NaN, index = match ? Number(match[2]) : NaN;
  if (!match || index < 1 || index > 12) throw new Error('Invalid budget month');
  return new Date(Date.UTC(index === 12 ? year + 1 : year, index === 12 ? 0 : index, 1)).toISOString();
}

// Live approvals only: not revoked, for the current policy, and not yet expired.
export function activeApprovals(status, now = Date.now()) {
  return (status?.approvals ?? []).filter(a => !a.revoked && a.policyHash === status.policyHash && Date.parse(a.expiresAt) > now);
}

// Pounds and pence above £100 and at most £200, or null.
export function ceilingAmount(text) {
  const value = String(text ?? '').trim();
  if (!/^\d{1,3}(\.\d{1,2})?$/.test(value)) return null;
  const amount = Number(value);
  return amount > 100 && amount <= 200 ? Math.round(amount * 100) / 100 : null;
}

export function initBudgetApproval({ api, node, button }) {
  let generation = 0;
  // BAC-M2: the outcome of an approve or revoke survives the panel reload it triggers, shown once in the re-rendered card.
  let carried = '';
  const money = value => new Intl.NumberFormat('en-GB', { style: 'currency', currency: 'GBP' }).format(Number(value ?? 0));
  const refusal = (error, fallback) => error?.status === 409 ? 'The budget changed. The latest status is shown; review it and try again.'
    : error?.status === 403 || error?.ownerAccess === true ? 'Unlock owner access for budget management in Connections first.' : fallback;
  // Shows a message now and keeps it for the card the reload renders.
  async function settle(token, message, text, reload) {
    if (token !== generation) return;
    message.textContent = text; carried = text;
    await reload();
  }

  // Renders the card into `target` from `status` (GET /api/budget/status, or null). `reload` refreshes the panel after a change.
  function render(target, status, reload) {
    const token = ++generation;
    target.replaceChildren(node('h3', 'Monthly AI ceiling'));
    // BAC-L1: an outcome carried across a reload is dropped when the card can only say it is unavailable.
    if (!status || status.conversionBasis?.enabled !== true) { carried = ''; target.append(node('p', 'Budget approval is unavailable.', 'muted')); return; }
    const message = node('p', '', 'muted'); message.setAttribute('role', 'status'); message.setAttribute('aria-live', 'polite');
    message.textContent = carried; carried = '';
    target.append(node('p', `${status.month} · ceiling ${money(status.ceilingGbp)} · committed ${money(status.committedGbp)}`));
    if (status.ready === false) target.append(node('p', status.detail, 'muted'));
    const active = activeApprovals(status);
    for (const approval of active) {
      const row = node('div', '', 'list-item');
      row.append(node('p', `Approved ${money(approval.ceilingGbp)} until ${approval.expiresAt}`));
      const phrase = node('input'); phrase.setAttribute('aria-label', `Type ${RevokePhrase} to revoke`); phrase.placeholder = RevokePhrase;
      row.append(phrase, button('Revoke this approval', async () => {
        try {
          await api(`/budget/approvals/${approval.id}/revoke`, { requestId: crypto.randomUUID(), expectedRevision: status.revision, confirmation: phrase.value });
          await settle(token, message, 'Approval revoked.', reload);
        } catch (error) {
          if (token !== generation) return;
          if (error?.status === 409) await settle(token, message, refusal(error, ''), reload);
          else message.textContent = refusal(error, 'The revocation wasn’t accepted.');
        }
      }));
      target.append(row);
    }
    if (status.environment !== 'Production') {
      target.append(node('p', 'Development budgets can’t be raised.', 'muted'), message); return;
    }
    const expires = monthEnd(status.month);
    const amount = node('input'); amount.value = '200.00'; amount.setAttribute('aria-label', 'Monthly AI ceiling in pounds');
    const phrase = node('input'); phrase.setAttribute('aria-label', `Type ${ApprovePhrase} to approve`); phrase.placeholder = ApprovePhrase;
    target.append(
      node('p', `Raise this month’s ceiling to an amount above £100 and at most £200. It ends at ${expires} (the start of next month, UTC) and must be approved again next month.`, 'muted'),
      amount, phrase,
      button('Approve this month’s ceiling', async () => {
        const ceiling = ceilingAmount(amount.value);
        if (ceiling === null) { message.textContent = 'Enter an amount above £100 and at most £200, in pounds and pence.'; return; }
        try {
          await api('/budget/approvals', { requestId: crypto.randomUUID(), policyHash: status.policyHash, month: status.month, ceilingGbp: ceiling,
            expiresAt: expires, expectedRevision: status.revision, confirmation: phrase.value });
          await settle(token, message, `Approved ${money(ceiling)} for ${status.month}.`, reload);
        } catch (error) {
          if (token !== generation) return;
          if (error?.status === 409) await settle(token, message, refusal(error, ''), reload);
          else message.textContent = refusal(error, 'The approval wasn’t accepted.');
        }
      }),
      message);
  }
  return { render, clear() { generation++; carried = ''; } };
}
