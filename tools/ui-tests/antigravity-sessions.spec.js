const { test, expect } = require('@playwright/test');

const config = (antigravity) => ({
  display: { language: 'en', theme: 'default' },
  pages: [],
  antigravity: { sessions: false, shareSessionTitles: false, shareConversation: false, phoneApprovals: false, replyOnStop: false, ...antigravity },
});

async function seed(page, cfg) {
  await page.goto('/panel/style.css');
  await page.evaluate((c) => localStorage.setItem('pb-demo-config', JSON.stringify(c)), cfg);
  await page.goto('/settings/#general');
}

async function openSessionsPanel(page, sessions) {
  await page.goto('/panel/');
  await page.evaluate(() => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({
      night: { enabled: false }, rules: [], shortcuts: [],
      display: { language: 'en' },
      pages: [{ id: 'one', title: 'One', widgets: [{ id: 's', type: 'sessions', x: 0, y: 0, w: 7, h: 6, options: {} }] }],
    }));
  });
  await page.reload();
  await expect(page.locator('.w').first()).toBeVisible();
  await page.evaluate(async (list) => {
    const { D, emit } = await import('/panel/main.js');
    window.__posted = [];
    const workBody = JSON.stringify({
      sessions: list,
      github: { user: null, notifications: 0, reviewRequests: [], myPrs: [], error: null },
    });
    const real = window.fetch;
    window.fetch = (url, init) => {
      const s = String(url);
      if (s.includes('/approvals/') && init?.method === 'POST') window.__posted.push(s);
      if (/\/api\/work(\?|$)/.test(s)) {
        return Promise.resolve(new Response(workBody, { headers: { 'Content-Type': 'application/json' } }));
      }
      return real(url, init);
    };
    D.work = JSON.parse(workBody);
    emit('work');
  }, sessions);
}

const posted = (page) => page.evaluate(() => window.__posted.map((u) => new URL(u, location.href).searchParams.toString()));

async function mockSpeechBridge(page) {
  await page.addInitScript(() => {
    window.__speechCalls = { listen: [], stop: [], cancel: [] };
    window.Android = {
      canListen: (_key) => true,
      listen: (_key, lang, offline) => {
        window.__speechCalls.listen.push({ lang, offline });
        return 42;
      },
      stopListening: (_key, id) => window.__speechCalls.stop.push(id),
      cancelListening: (_key, id) => window.__speechCalls.cancel.push(id),
    };
  });
}

test('Antigravity session switches save and survive reload', async ({ page }) => {
  await seed(page, config({}));
  const sessToggle = page.locator('[data-bind="antigravity.sessions"]');
  const titleToggle = page.locator('[data-bind="antigravity.shareSessionTitles"]');
  const convToggle = page.locator('[data-bind="antigravity.shareConversation"]');
  const replyToggle = page.locator('[data-bind="antigravity.replyOnStop"]');
  await expect(sessToggle).not.toBeChecked();
  await expect(titleToggle).not.toBeChecked();
  await expect(convToggle).not.toBeChecked();
  await expect(replyToggle).not.toBeChecked();

  await page.locator('label.switch', { has: sessToggle }).click();
  await titleToggle.check();
  await convToggle.check();
  await replyToggle.check();

  await page.locator('#save').click();
  await expect(page.locator('#toast')).toHaveText(/^Saved/);

  await page.reload();
  await expect(page.locator('[data-bind="antigravity.sessions"]')).toBeChecked();
  await expect(page.locator('[data-bind="antigravity.shareSessionTitles"]')).toBeChecked();
  await expect(page.locator('[data-bind="antigravity.shareConversation"]')).toBeChecked();
  await expect(page.locator('[data-bind="antigravity.replyOnStop"]')).toBeChecked();
});

test('AI sessions widget renders Antigravity glyph, title and token note', async ({ page }) => {
  await openSessionsPanel(page, [{
    id: 'antigravity:conv-1', tool: 'antigravity', name: 'phonebox-conv', project: 'phonebox',
    status: 'busy', waitingFor: null, since: Date.now() - 10_000, startedAt: Date.now() - 120_000,
    model: 'gemini-4-carbon-medium', totalTokens: 4200, inputTokens: 3000, outputTokens: 1200,
  }]);

  const row = page.locator('button.sess');
  await expect(row).toHaveCount(1);
  await expect(row.locator('.tl.antigravity')).toHaveText('✦');
  await expect(row.locator('.nm')).toHaveText('phonebox');

  await row.click();
  const dialog = page.getByRole('dialog');
  await expect(dialog.locator('.session-panel-head')).toContainText('✦ Antigravity');
  await expect(dialog.locator('.session-note')).toContainText('Token totals are for this local session');
});

test('Antigravity session details show conversation under Antigravity and off note when disabled', async ({ page }) => {
  const now = Date.now();
  await openSessionsPanel(page, [{
    id: 'antigravity:conv-2', tool: 'antigravity', name: 'phonebox-conv', project: 'phonebox',
    status: 'idle', waitingFor: null, since: now - 10_000, startedAt: now - 120_000,
    model: 'gemini-4-carbon-medium', totalTokens: 4200, inputTokens: 3000, outputTokens: 1200,
  }]);

  await page.evaluate((ts) => {
    const real = window.fetch;
    window.__convEnabled = true;
    window.fetch = async (...args) => {
      if (!String(args[0]).includes('/work/conversation')) return real(...args);
      if (!window.__convEnabled) {
        return new Response('{"enabled":false}', { headers: { 'Content-Type': 'application/json' } });
      }
      return new Response(JSON.stringify({
        enabled: true,
        steps: [
          { tool: 'read_file', detail: 'main.js', at: ts - 20_000, running: false },
          { tool: 'edit_file', detail: 'basic.js', at: ts - 5_000, running: true },
        ],
        messages: [
          { role: 'user', text: 'Update the panel', at: ts - 30_000 },
          { role: 'assistant', text: 'Done:\n\n- Added reply card\n- Added mic button', at: ts - 4_000 },
        ],
      }), { headers: { 'Content-Type': 'application/json' } });
    };
  }, now);

  await page.locator('button.sess').click();
  const dialog = page.getByRole('dialog');
  await expect(dialog.locator('.conv-step')).toHaveCount(2);
  await expect(dialog.locator('.conv-step.on')).toContainText('edit_file');
  await expect(dialog.locator('.conv-msg.assistant .conv-who')).toHaveText('Antigravity');
  await expect(dialog.locator('.conv-msg.assistant ul li')).toHaveText(['Added reply card', 'Added mic button']);

  await dialog.getByRole('button', { name: 'Close session details' }).click();
  await page.evaluate(() => { window.__convEnabled = false; });
  await page.locator('button.sess').click();
  await expect(dialog.locator('.session-conv')).toContainText('Show Antigravity sessions');
  await expect(dialog.locator('.session-conv')).toContainText('Show the conversation on the phone');
  await expect(dialog.locator('.conv-msg, .conv-step')).toHaveCount(0);
});

test('Antigravity reply card shows logo, Hide, mic dictation without auto-send, and Send', async ({ page }) => {
  await mockSpeechBridge(page);
  await openSessionsPanel(page, [{
    id: 'antigravity:conv-3', tool: 'antigravity', name: 'phonebox-conv', project: 'phonebox',
    status: 'idle', waitingFor: null, since: Date.now() - 5_000, startedAt: Date.now() - 60_000,
    model: 'gemini-4-carbon-medium', totalTokens: 1200,
  }]);

  const replyText = 'Finished the patch.\nShould I run the full test suite next?';
  await page.evaluate((detail) => window.PhoneBoxDemo.ask({
    kind: 'question', custom: true, reply: true, source: 'Antigravity', session: 'conv-3',
    tool: 'Antigravity finished: reply', detail, project: 'phonebox', cwd: 'C:\\Dev\\phonebox',
  }), replyText);

  const card = page.locator('#approval');
  await expect(card).toBeVisible();
  await expect(card.locator('#apLogo.antigravity')).toHaveText('✦');
  await expect(card.locator('#apDetail')).toHaveText(replyText);
  await expect(card.locator('#apReplyHide')).toBeVisible();
  await expect(card.locator('#apCustomMic')).toBeVisible();

  await card.locator('#apCustomMic').click();
  await expect(card.locator('#apCustomMic')).toHaveClass(/\bon\b/);
  await page.evaluate(() => window.onAndroidSpeech('partial', 'yes run', 42));
  await expect(card.locator('#apCustomText')).toHaveValue('yes run');
  await page.evaluate(() => window.onAndroidSpeech('final', 'yes run all tests', 42));
  await expect(card.locator('#apCustomText')).toHaveValue('yes run all tests');
  await expect(card).toBeVisible(); // must NOT auto-send
  expect(await posted(page)).toEqual([]);

  await card.locator('#apCustomSend').click();
  await expect(card).toBeHidden();
  expect(await posted(page)).toEqual(['decision=answer&value=yes+run+all+tests']);
});

test('Hidden reply card turns session row green with inline reply composer and mic', async ({ page }) => {
  await mockSpeechBridge(page);
  await openSessionsPanel(page, [{
    id: 'antigravity:conv-4', tool: 'antigravity', name: 'phonebox-conv', project: 'phonebox',
    status: 'idle', waitingFor: null, since: Date.now() - 5_000, startedAt: Date.now() - 60_000,
    model: 'gemini-4-carbon-medium', totalTokens: 1500,
  }]);

  await page.evaluate(() => {
    const real = window.fetch;
    window.fetch = async (...args) => String(args[0]).includes('/work/conversation')
      ? new Response(JSON.stringify({
        enabled: true,
        steps: [{ tool: 'write_file', detail: 'notes.md', at: Date.now() - 3_000, running: false }],
        messages: [
          { role: 'user', text: 'Write notes', at: Date.now() - 20_000 },
          { role: 'assistant', text: 'Wrote notes.md. Want a summary?', at: Date.now() - 3_000 },
        ],
      }), { headers: { 'Content-Type': 'application/json' } }) : real(...args);
  });

  await page.evaluate(() => window.PhoneBoxDemo.ask({
    kind: 'question', custom: true, reply: true, source: 'Antigravity', session: 'conv-4',
    tool: 'Antigravity finished: reply', detail: 'Wrote notes.md. Want a summary?', project: 'phonebox', cwd: 'C:\\Dev\\phonebox',
  }));

  const card = page.locator('#approval');
  await expect(card).toBeVisible();
  await card.locator('#apReplyHide').click();
  await expect(card).toBeHidden();
  expect(await posted(page)).toEqual([]); // Hide must NOT post skip

  const row = page.locator('button.sess');
  await expect(row).toHaveClass(/reply-ready/);
  await expect(row.locator('.reply-badge')).toHaveText('Reply');

  await row.click();
  const dialog = page.getByRole('dialog');
  await expect(dialog.locator('.conv-msg.assistant .conv-who')).toHaveText('Antigravity');
  const reply = dialog.locator('.session-reply');
  await expect(reply).toBeVisible();
  await expect(reply.locator('.ag-reply-head')).toContainText('Waiting for your reply');
  await expect(reply.locator('.ag-reply-mic')).toBeVisible();

  await reply.locator('.ag-reply-mic').click();
  await page.evaluate(() => window.onAndroidSpeech('partial', 'sure summarize', 42));
  await expect(reply.locator('.ag-reply-field')).toHaveValue('sure summarize');
  await page.evaluate(() => window.onAndroidSpeech('final', 'sure summarize it', 42));
  await expect(reply.locator('.ag-reply-field')).toHaveValue('sure summarize it');
  expect(await posted(page)).toEqual([]);

  await reply.locator('.ag-reply-send').click();
  await expect(reply).toBeHidden();
  await expect(row).not.toHaveClass(/reply-ready/);
  expect(await posted(page)).toEqual(['decision=answer&value=sure+summarize+it']);
});
