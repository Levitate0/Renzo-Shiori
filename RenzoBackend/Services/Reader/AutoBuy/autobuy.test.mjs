// Run: node --test RenzoBackend/Services/Reader/AutoBuy/autobuy.test.mjs
// Feeds button labels, dialog texts and hosts through autobuy.js's own rules
// (review findings 3, 4 and CR-8, 2026-11-28). No DOM: the script only needs
// a window to hang its functions on.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import vm from 'node:vm';

const src = fs.readFileSync(new URL('./autobuy.js', import.meta.url), 'utf8');
const window = {};
vm.runInNewContext(src, { window, location: { href: 'https://site.example/' } });
const { eligible, dialogOk, sameSite, saidKind } = window.__rzAutoBuyRules;

test('one-chapter buttons are eligible', () => {
  for (const t of ['Unlock this chapter', 'Unlock Chapter 50 (10 coins)', 'Buy for 30 coins', 'Unlock 1 chapter', 'Read now for 5 points', 'Purchase'])
    assert.ok(eligible(t), t);
});

test('packs, bulk unlocks, plans and real money are not', () => {
  for (const t of [
    'Buy 100 coins', 'Get 500 points', 'Unlock 10 chapters (270 coins)', 'Unlock entire series',
    'Unlock whole season', 'Buy premium', 'Purchase monthly plan', 'Unlock all', 'Buy bundle',
    'Unlock for 4,99', 'Buy for 15 zł', 'Unlock $1.99', 'Unlock next 3 episodes', 'Sign in to unlock',
  ])
    assert.ok(!eligible(t), t);
});

test('a dialog about money, packs or plans is never confirmed', () => {
  assert.ok(dialogOk('Unlock Chapter 12 for 30 coins? OK Cancel'));
  for (const t of [
    'Not enough coins. Buy 100 coins for $0.99? Continue',
    'Unlock 10 chapters for 270 coins? Confirm',
    'Start your premium subscription. Proceed',
    'This will charge 4,99 to your card. OK',
  ])
    assert.ok(!dialogOk(t), t);
});

test('the saved password only goes to the site or its subdomains', () => {
  assert.ok(sameSite('site.example', 'site.example'));
  assert.ok(sameSite('www.site.example', 'site.example'));
  assert.ok(sameSite('auth.site.example', 'www.site.example'));
  for (const h of ['discord.com', 'accounts.google.com', 'evilsite.example', 'site.example.evil.io', null])
    assert.ok(!sameSite(h, 'site.example'), String(h));
});

test('what the site said is logged as a kind, never its text', () => {
  assert.equal(saidKind('Invalid email or password'), 'wrong login');
  assert.equal(saidKind('Too many attempts, try again later'), 'too many attempts');
  assert.equal(saidKind('Welcome back, jane@mail.example'), 'other message (31 chars)');
});

test('only the asked chapter\'s button is pressed (finding 88)', () => {
  const { forChapter } = window.__rzAutoBuyRules;
  const c = (t, card) => ({ t, card: card ?? t });
  const series = [c('Unlock', 'Chapter 12 Unlock'), c('Unlock', 'Chapter 13 Unlock'), c('Unlock', 'Ch. 14 Unlock')];
  assert.deepEqual(forChapter(series, 13).map((x) => x.card), ['Chapter 13 Unlock']);
  assert.deepEqual(forChapter(series, 15), []);
  assert.deepEqual(forChapter([c('Unlock Chapter 13 (30 coins)')], 12), [], 'teaser for another chapter');
  const own = [c('Unlock with coins', 'Price 30 coins Unlock with coins'), c('Unlock with ticket')];
  assert.equal(forChapter(own, 12).length, 2, 'a chapter page whose buttons name no chapter');
  assert.equal(forChapter([c('Unlock Chapter 22.5')], 22.5).length, 1);
});

test('the per-chapter coin limit holds, and an unknown price never passes (finding 89)', () => {
  const { overLimit } = window.__rzAutoBuyRules;
  assert.equal(overLimit(30, 100), null);
  assert.equal(overLimit(100, 100), null);
  assert.equal(overLimit(300, 100), 'over-limit');
  assert.equal(overLimit(null, 100), 'unknown-price');
  assert.equal(overLimit(30, null), null);
});

test('the price is the number next to the coins (finding 30)', () => {
  const { coinPrice } = window.__rzAutoBuyRules;
  assert.equal(coinPrice('Unlock Chapter 50 (10 coins)'), 10);
  assert.equal(coinPrice('Unlock Chapter 5 (30 coins)'), 30);
  assert.equal(coinPrice('Buy for 1,200 points'), 1200);
  assert.equal(coinPrice('Coins: 45 Unlock'), 45);
  assert.equal(coinPrice('Unlock Chapter 12'), null);
});

test('a cookie banner is not the purchase confirmation (finding 123)', () => {
  const { aboutBuy } = window.__rzAutoBuyRules;
  assert.ok(aboutBuy('Unlock Chapter 12 for 30 coins? OK Cancel'));
  assert.ok(aboutBuy('Spend 30 points? Yes'));
  for (const t of ['We use cookies to improve your experience. OK', 'Privacy settings: Accept', 'Are you sure? OK'])
    assert.ok(!aboutBuy(t), t);
});

test('a buy button is pressed only once it has stayed put (EZmanga/Magus, 2026-12-02)', () => {
  const { steady } = window.__rzAutoBuyRules;
  const ssr = { isConnected: true }, live = { isConnected: true };
  assert.ok(!steady(ssr, 0));
  assert.ok(!steady(ssr, 2000));
  assert.ok(!steady(null, 2500));     // swapped for a loading view
  assert.ok(!steady(live, 3000));     // the live button: the clock starts again
  assert.ok(!steady(live, 5500));
  assert.ok(steady(live, 6000));
  live.isConnected = false;
  assert.ok(!steady(live, 9000));
});

test('"premium chapter" is one chapter; a premium plan is not (Magus/EZmanga, 2026-12-03)', () => {
  assert.ok(dialogOk('Unlock Chapter This premium chapter is waiting to be unlocked. Ready to dive in? Chapter 208 Cost to Unlock: 100 coins Your Balance: 1250 coins Unlock Chapter for 100 coins Cancel'));
  assert.ok(eligible('Unlock premium chapter'));
  assert.ok(!dialogOk('Go premium: read everything for 300 coins'));
  assert.ok(!eligible('Get Premium'));
});
