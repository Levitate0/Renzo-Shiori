// Generic "buy this chapter" helper, injected into the chapter page by
// ChapterAutoBuyService. It knows no site: it reads what any coin site shows a
// person (a buy/unlock button, a price, a balance, a sign-in prompt) and clicks
// the site's own button. State lives in sessionStorage so it survives the
// reload some sites do after a purchase. Each step calls __rzStep(name).
(function () {
  var KEY = "__rz_autobuy";
  function load() { try { return JSON.parse(sessionStorage.getItem(KEY) || "{}"); } catch (e) { return {}; } }
  function save(s) { try { sessionStorage.setItem(KEY, JSON.stringify(s)); } catch (e) { } }

  function vis(e) {
    var r = e.getBoundingClientRect(); var s = getComputedStyle(e);
    return r.width > 0 && r.height > 0 && s.visibility !== "hidden" && s.display !== "none" && s.opacity !== "0";
  }
  function label(e) {
    return (e.innerText || e.value || e.getAttribute("aria-label") || e.getAttribute("title") || "")
      .replace(/\s+/g, " ").trim();
  }
  // The number that goes with the coins/points, not the first number in the
  // label: "Unlock Chapter 50 (10 coins)" is 10, not 50 (review finding 30).
  function coinPrice(t) {
    var m = /(\d[\d,]*)\s*(?:coins?|points?|gems?|tokens?)\b/i.exec(t || "") ||
            /\b(?:coins?|points?|gems?|tokens?)\s*[:x\u00d7]?\s*(\d[\d,]*)/i.exec(t || "");
    return m ? parseFloat(m[1].replace(/,/g, "")) : null;
  }

  // Never a single-chapter purchase: real money, coin packs, bundles, top-ups,
  // plans. A price with cents ("4,99", "15.00") is money too.
  var MONEY = /[$€£¥₩₹₱₽₺₫฿]|zł|\b(usd|eur|gbp|cad|aud|inr|php|idr|brl|pln|rub|thb|vnd|jpy|krw|rp|paypal|card)\b|\d[.,]\d{2}\b/i;
  var NOT_ONE_CHAPTER = /\b(all|bundle|packs?|package|season|volume|wallet|top ?up|recharge|subscribe|subscription|vip|membership|pass|gift|earn|shop|store|get( my)? coins|(buy|purchase|get) (more )?coins|download|entire|whole|batch|bulk|premium(?! (chapter|episode))|plans?|monthly|month|yearly|annual|lifetime|unlimited|unlock (the )?series)\b/i;
  // "Unlock 10 chapters", "next 3 episodes": anything but one.
  var MULTI = /\b(?!1\b)\d+\s*(chapters?|episodes?|eps?)\b/i;
  // "Buy 100 coins", "Get 500 points": a pack, whatever else the label says.
  var PACK = /\b(buy|get|purchase|add)\s+\d[\d,.]*\s*(coins?|points?|gems?|tokens?|credits?)\b/i;
  // A confirm dialog that talks about any of these is not a one-chapter buy.
  var BULK_DIALOG = /\b(subscribe|subscription|membership|vip|premium(?! (chapter|episode))|top ?up|recharge|bundle|entire|whole series|all chapters|auto[- ]?renew)\b/i;
  var BUY = /\b(unlock|buy|purchase)\b|\bread (now )?for\b/i;
  var SIGN_IN = /\b(log ?in|sign ?in|register|sign ?up)\b/i;
  var BAD_HREF = /\/(coins?|coin-shop|wallet|shop|store|login|signin|sign-in|register|signup|account|premium|subscribe)\b/i;
  var SIGNED_OUT = /\b(log ?in|sign ?in)\b[^.\n|]{0,40}\b(unlock|read|buy|purchase|continue|access|view)\b|\bplease (log|sign) ?in\b|\b(log|sign) ?in (required|first)\b/i;
  var NO_COINS = /\bnot enough\b|\binsufficient\b|\bneed more coins\b|\bdon'?t have enough\b|\blow balance\b|\bbalance is too low\b/i;

  function bodyText() { return document.body ? document.body.innerText : ""; }
  // Readers' comments say "log in to read replies" too: not the site signing us out.
  var COMMENTS = "[id*=comment],[class*=comment],[id*=disqus],[class*=disqus],textarea,[contenteditable=true]";
  function signInText() {
    var t = bodyText();
    document.querySelectorAll(COMMENTS).forEach(function (e) { var x = e.innerText; if (x) t = t.split(x).join(" "); });
    return t;
  }
  // A cookie/consent banner is a "dialog" with an OK button too; confirming it used
  // up the one confirmation the purchase gets. Only a dialog about the buy counts.
  var CONSENT = /\bcookies?\b|\bconsent\b|\bgdpr\b|\bprivacy\b|\btracking\b/i;
  var ABOUT_BUY = /\b(unlock|buy|purchase|spend|coins?|points?|chapter|episode)\b/i;
  function aboutBuy(t) { return ABOUT_BUY.test(t) && !CONSENT.test(t); }
  function count(re, t) { var g = new RegExp(re.source, "gi"); return (t.match(g) || []).length; }

  // Whether a button label reads as buying exactly one chapter with coins.
  function eligible(t) {
    return !!t && t.length <= 80 && BUY.test(t) &&
      !MONEY.test(t) && !NOT_ONE_CHAPTER.test(t) && !SIGN_IN.test(t) && !MULTI.test(t) && !PACK.test(t);
  }
  // Whether a dialog's whole text is safe to confirm.
  function dialogOk(t) {
    return !MONEY.test(t) && !MULTI.test(t) && !PACK.test(t) && !BULK_DIALOG.test(t);
  }

  function candidates() {
    var out = [];
    document.querySelectorAll("button,a,[role=button],input[type=submit],input[type=button]").forEach(function (e) {
      if (!vis(e)) return;
      var t = label(e);
      if (!eligible(t)) return;
      var href = e.tagName === "A" ? (e.getAttribute("href") || "") : "";
      if (href && href !== "#" && !/^javascript:/i.test(href)) {
        try {
          var u = new URL(href, location.href);
          if (u.origin !== location.origin || BAD_HREF.test(u.pathname)) return;
        } catch (x) { return; }
      }
      var score = 0;
      if (/coin|point|\d/i.test(t)) score += 3;
      if (/chapter|episode/i.test(t)) score += 2;
      if (e.tagName !== "A") score += 1;
      out.push({ e: e, t: t, score: score, card: cardText(e) });
    });
    out.sort(function (a, b) { return b.score - a.score; });
    return out;
  }

  // The button's label with the text of the small card around it.
  function cardText(e) {
    var box = e, best = label(e);
    for (var i = 0; i < 4 && box.parentElement; i++) {
      box = box.parentElement;
      var t = label(box);
      if (t.length > 300) break;
      best = t;
    }
    return best;
  }
  function chapterNums(t) {
    var out = [], re = /\b(?:chapter|chap|ch|episode|ep)\.?\s*#?\s*(\d+(?:\.\d+)?)/gi, m;
    while ((m = re.exec(t))) out.push(parseFloat(m[1]));
    return out;
  }
  // Only the button for chapter n. When any button's card names a chapter
  // (a series page lists an "Unlock" per chapter; a free chapter can carry a
  // teaser for the next one), only one naming n may be pressed. A page whose
  // buttons name no chapter is the chapter's own page. The first button on
  // the page used to be bought (finding 88).
  function forChapter(cs, n) {
    if (n == null || isNaN(n)) return cs;
    var named = cs.map(function (c) { return chapterNums(c.card); });
    if (!named.some(function (ns) { return ns.length > 0; })) return cs;
    return cs.filter(function (c, i) { return named[i].indexOf(n) >= 0; });
  }

  function priceFor(c) {
    if (!c) return null;
    var p = coinPrice(c.t);
    if (p != null) return p;
    // The card the button sits in: "PRICE 100", "100 coins".
    var box = c.e;
    for (var i = 0; i < 5 && box.parentElement; i++) {
      box = box.parentElement;
      var t = label(box);
      if (t.length > 500) break;
      var m = /\bprice\W{0,12}(\d[\d,]*)/i.exec(t) || /(\d[\d,]*)\s*(coins?|points?)\b/i.exec(t);
      if (m) return parseFloat(m[1].replace(/,/g, ""));
    }
    return null;
  }

  function balance() {
    var t = bodyText();
    var m = /\b(?:coin balance|balance|your coins|coins?\s*:)\W{0,15}(\d[\d,]*)/i.exec(t);
    return m ? parseFloat(m[1].replace(/,/g, "")) : null;
  }

  function readable() {
    var n = 0;
    for (var i = 0; i < document.images.length; i++) {
      var im = document.images[i];
      if (im.naturalHeight >= 500 && im.naturalWidth >= 300 && vis(im)) n++;
    }
    return n >= 2;
  }

  function dialogs() {
    return Array.prototype.filter.call(document.querySelectorAll(
      "[role=dialog],[role=alertdialog],[aria-modal=true],dialog[open],.modal,.swal2-popup,[class*=modal],[class*=dialog],[class*=popup]"),
      vis);
  }

  // A server-rendered page shows its buy button before its script is live, and
  // some then swap it for a loading view while they check the sign-in: a click
  // in that window does nothing (EZmanga/Magus, 2026-12-02). Only a button that
  // has stayed the same element for STEADY_MS counts. Kept on window: the
  // script is injected afresh for every step.
  var STEADY_MS = 3000;
  function steady(e, now) {
    var s = window.__rzSeen;
    if (!e || !s || s.e !== e || e.isConnected === false) { window.__rzSeen = e ? { e: e, at: now } : null; return false; }
    return now - s.at >= STEADY_MS;
  }

  function confirmInDialog() {
    var ds = dialogs();
    for (var i = 0; i < ds.length; i++) {
      var dt = label(ds[i]);
      if (!dialogOk(dt) || !aboutBuy(dt)) continue;
      var bs = ds[i].querySelectorAll("button,a,[role=button],input[type=submit],input[type=button]");
      for (var j = 0; j < bs.length; j++) {
        var b = bs[j], t = label(b);
        // The confirm can stay disabled until the dialog has loaded the balance;
        // a click then does nothing, so wait for it instead of counting it.
        if (!vis(b) || !t || t.length > 60 || b.disabled || b.getAttribute("aria-disabled") === "true") continue;
        if (/\b(cancel|no|close|back|later)\b/i.test(t) || MONEY.test(t) || NOT_ONE_CHAPTER.test(t) || SIGN_IN.test(t) || MULTI.test(t) || PACK.test(t)) continue;
        if (/\b(confirm|yes|unlock|buy|purchase|ok|okay|continue|spend|proceed|use)\b/i.test(t)) { b.click(); return t; }
      }
    }
    return null;
  }

  // Whether the owner's per-chapter limit lets a buy at this price go ahead:
  // null when it may, else why not. An unknown price never passes (finding 89).
  function overLimit(price, max) {
    if (max == null) return null;
    if (price == null || isNaN(price)) return "unknown-price";
    return price > max ? "over-limit" : null;
  }

  window.__rzStep = function (step, dry, chapter, maxCoins) {
    var s = load();
    if (step === "inspect") {
      var all = candidates(), cs = forChapter(all, chapter == null ? null : parseFloat(chapter));
      var best = cs[0] || null, t = bodyText();
      var r = {
        url: location.href,
        // Images alone prove nothing while a buy button is up (covers, ads).
        readable: all.length === 0 && readable(),
        signedOut: SIGNED_OUT.test(signInText()),
        buttons: cs.slice(0, 4).map(function (c) { return c.t; }),
        price: priceFor(best),
        balance: balance(),
        clicked: false
      };
      var lowBalance = r.price != null && r.balance != null && r.balance < r.price;
      if (!r.signedOut && best && !lowBalance) r.limit = overLimit(r.price, maxCoins == null ? null : parseFloat(maxCoins));
      if (!dry && !r.signedOut && best && !lowBalance && !r.limit) {
        window.confirm = function () { return true; };
        window.alert = function () { };
        s = { clicked: true, button: best.t, noCoins: count(NO_COINS, t), signedOut: count(SIGNED_OUT, signInText()) };
        save(s);
        // Clicked just after this step answers: a site that reloads the page
        // on purchase would otherwise lose the answer along with the page.
        var target = best.e;
        setTimeout(function () { target.click(); }, 50);
        r.clicked = true;
      } else {
        save({});
      }
      return JSON.stringify(r);
    }
    // Wait for the page to finish deciding what it shows: an app that checks
    // the sign-in after loading renders "sign in to unlock" first and the buy
    // button a moment later.
    if (step === "settle") {
      var cs = candidates();
      if (cs.length === 0) { steady(null, 0); return readable() ? "settled" : null; }
      return steady(cs[0].e, Date.now()) ? "settled" : null;
    }
    if (!s.clicked) return "skip";
    var now = bodyText();
    if (count(NO_COINS, now) > (s.noCoins || 0)) {
      var m = new RegExp(".{0,80}(" + NO_COINS.source + ").{0,80}", "i").exec(now.replace(/\n+/g, " "));
      return JSON.stringify({ noCoins: true, text: m ? m[0].trim() : "" });
    }
    if (count(SIGNED_OUT, signInText()) > (s.signedOut || 0)) return "signedOut";
    if (step === "confirm") {
      if (s.confirmed) return null;
      var c = confirmInDialog();
      if (c) { s.confirmed = true; save(s); return "confirmed"; }
      return null;
    }
    // "outcome": a second confirmation can still appear.
    if (!s.confirmed && confirmInDialog()) { s.confirmed = true; save(s); return null; }
    // The button that was clicked is gone and nothing complained: bought, or
    // at least worth the server's own check.
    var still = candidates().some(function (c) { return c.t === s.button; });
    if (!still && dialogs().length === 0) return "gone";
    return null;
  };

  // Sign-in with the saved login, for sites that keep it outside cookies (a
  // token in the page's storage), so the server's session doesn't reach the
  // browser. Fills the site's own form. Never touches a captcha: one on the
  // form ends the attempt.
  var CAPTCHA = "iframe[src*='challenges.cloudflare.com'],.cf-turnstile,.g-recaptcha,.h-captcha,iframe[src*='recaptcha'],iframe[src*='hcaptcha']";
  function passwordField() {
    return Array.prototype.filter.call(document.querySelectorAll("input[type=password]"), vis)[0] || null;
  }
  function setVal(el, v) {
    el.focus();
    el.select();
    // Typed through the browser's editing command: the events are the ones a
    // keyboard makes (trusted beforeinput/input), which some form libraries
    // insist on. A synthetic event is the fallback.
    var typed = false;
    try { typed = document.execCommand("insertText", false, v) && el.value === v; } catch (e) { }
    if (!typed) {
      var d = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value");
      d.set.call(el, v);
      el.dispatchEvent(new Event("input", { bubbles: true }));
    }
    el.dispatchEvent(new Event("change", { bubbles: true }));
    el.dispatchEvent(new FocusEvent("blur"));
    el.dispatchEvent(new FocusEvent("focusout", { bubbles: true }));
  }
  // The site's own host or a subdomain of it ("www." dropped). The saved
  // password only ever goes there: never to a "Sign in with Google/Discord"
  // page, a link someone posted in the comments, or a form posting elsewhere.
  function sameSite(h, site) {
    if (!h || !site) return false;
    h = h.toLowerCase(); var base = site.toLowerCase().replace(/^www\./, "");
    return h === base || h === "www." + base || h.slice(-(base.length + 1)) === "." + base;
  }
  function hostOf(href) { try { return new URL(href, location.href).hostname; } catch (e) { return null; } }

  window.__rzLogin = function (step, user, pass, site) {
    if (step === "open") {
      site = user; // open takes only the site host
      if (passwordField()) return sameSite(location.hostname, site) ? "form" : "offsite";
      var els = Array.prototype.filter.call(document.querySelectorAll("a,button,[role=button]"), function (e) {
        var t = label(e);
        return vis(e) && t.length < 40 && /\b(log ?in|sign ?in)\b/i.test(t) && !/\bwith\b/i.test(t);
      });
      var own = [];
      for (var i = 0; i < els.length; i++) {
        var h = els[i].tagName === "A" ? els[i].getAttribute("href") : null;
        if (h && h.charAt(0) !== "#" && !/^javascript:/i.test(h)) {
          if (sameSite(hostOf(h), site)) { location.href = els[i].href; return "nav"; }
          continue; // a sign-in link to another site
        }
        own.push(els[i]);
      }
      if (own[0]) { own[0].click(); return "click"; }
      return "none";
    }
    if (step === "form") return passwordField() ? "ready" : null;
    if (step === "submit") {
      var pw = passwordField();
      if (!pw) return "noform";
      if (!sameSite(location.hostname, site)) return "offsite";
      var form = pw.form || pw.closest("form");
      if (form && form.getAttribute("action") && !sameSite(hostOf(form.getAttribute("action")), site)) return "offsite";
      var scope = form || document;
      if (scope.querySelector(CAPTCHA) || document.querySelector(CAPTCHA)) return "captcha";
      var inputs = Array.prototype.filter.call(scope.querySelectorAll("input"), function (i) {
        return vis(i) && i !== pw && /^(text|email|tel|)$/i.test(i.type || "");
      });
      var u = inputs.filter(function (i) {
        return i.type === "email" || /email|user|login|name|account/i.test((i.name || "") + (i.id || "") + (i.autocomplete || "") + (i.placeholder || ""));
      })[0] || inputs[0];
      if (!u) return "nouser";
      setVal(u, user); setVal(pw, pass);
      var btn = Array.prototype.filter.call(scope.querySelectorAll("button,input[type=submit]"), function (b) {
        return vis(b) && (b.type === "submit" || /\b(log ?in|sign ?in|continue|submit)\b/i.test(label(b)));
      })[0];
      if (btn) btn.click(); else if (pw.form) pw.form.requestSubmit(); else return "nosubmit";
      return "submitted";
    }
    if (step === "done") return passwordField() ? null : "done";
    // What KIND of thing the site said after the submit (an error under the
    // form, a toast), so a refused sign-in is logged with its reason. Never
    // the text itself: it can carry the account's email or name. "-" when
    // nothing shows.
    if (step === "said") {
      var seen = [];
      Array.prototype.forEach.call(document.querySelectorAll(
        "[role=alert],[aria-live],[class*=error],[class*=invalid],[class*=toast],[class*=alert],[class*=danger]"), function (e) {
        var t = vis(e) ? (e.innerText || "").replace(/\s+/g, " ").trim() : "";
        if (t && t.length <= 160 && seen.indexOf(t) < 0) seen.push(t);
      });
      return seen.length ? saidKind(seen.join(" / ")) : "-";
    }
    return null;
  };
  // A fixed label for a message the site showed after a sign-in.
  function saidKind(t) {
    if (/invalid|incorrect|wrong|does ?n[o']t match|not match|not found|no account/i.test(t)) return "wrong login";
    if (/too many|rate limit|try again later|temporarily|locked/i.test(t)) return "too many attempts";
    if (/verif|confirm your|activate/i.test(t)) return "account needs verification";
    if (/captcha|robot|human/i.test(t)) return "captcha";
    if (/unauthori[sz]ed|forbidden|\b40[13]\b/i.test(t)) return "unauthorized";
    return "other message (" + t.length + " chars)";
  }

  // For the tests in autobuy.test.mjs; the page gains nothing from these.
  window.__rzAutoBuyRules = { eligible: eligible, dialogOk: dialogOk, aboutBuy: aboutBuy, sameSite: sameSite, steady: steady, saidKind: saidKind, forChapter: forChapter, overLimit: overLimit, coinPrice: coinPrice };
  return true;
})();
