// Run: NODE_PATH=<directory containing playwright> node --test tests/ui/frontend.test.cjs
// All /ui traffic is a local fixture. Never contacts Microsoft or allocates a PC.
const { test, before, after } = require("node:test");
const assert = require("node:assert/strict");
const http = require("node:http");
const fs = require("node:fs");
const path = require("node:path");
const { chromium } = require("playwright");
let server, browser, origin;
// Pages are addressed by hash; the left nav is a drawer on phones, so tests switch pages the same way a link does.
const openPage = (page, name) => page.evaluate(n => { location.hash = n; }, name);
const fixtureStreams = new Map();
test('performance: closed drawers do not fetch activity or recordings and healthy SSE replaces polling', async () => {
  const page=await browser.newPage();
  const f=await fixture(page,{me:{authenticated:true,authorized:true,csrfToken:'fixture',conversationId:'conv-1',chatReady:true,capabilities:{sessionCheckout:true}}});
  await page.goto(origin); await page.locator('#message:enabled').waitFor();
  await page.waitForTimeout(3500);
  assert.equal(f.calls.filter(c=>c.path==='/ui/activity').length,0);
  assert.equal(f.calls.filter(c=>c.path==='/ui/recordings').length,0);
  assert.equal(f.calls.filter(c=>c.path==='/ui/conversations/conv-1').length,1);
  await openPage(page,'activity');
  await page.waitForTimeout(100);
  assert.equal(f.calls.filter(c=>c.path==='/ui/activity').length,1);
  await openPage(page,'recordings');
  await page.waitForTimeout(100);
  assert.equal(f.calls.filter(c=>c.path==='/ui/recordings').length,1);
  await page.close();
});
test('performance: slow profile requests do not hold workspace controls in connecting state', async () => {
  const page=await browser.newPage(); await fixture(page);
  let release;const stalled=new Promise(r=>release=r);
  await page.route('**/ui/profile',async r=>{await stalled;await r.fulfill({json:{theme:'system',autoStart:false,idleMinutes:15,prompts:[],version:0}});});
  await page.goto(origin);await page.locator('#message:enabled').waitFor();
  try { assert.equal(await page.locator('#refresh').isDisabled(),false); }
  finally { release(); await page.close(); }
});
test('performance: recording click shows progress immediately without claiming success', async () => {
  const page=await browser.newPage();await fixture(page,{me:{authenticated:true,authorized:true,csrfToken:'fixture',conversationId:'conv-1',chatReady:true,capabilities:{sessionCheckout:true}},state:snapshot({session:{id:'pc-1',status:'ready',canWatch:true,canEnd:true,recordingId:'recording-1',recordingOn:true}})});
  let release;const stalled=new Promise(r=>release=r);
  await page.route('**/ui/recordings/recording-1/toggle',async r=>{await stalled;await r.fulfill({json:{accepted:true}});});
  await page.goto(origin);await page.locator('#recording-toggle:enabled').waitFor();await page.locator('#recording-toggle').click();
  try {
    assert.equal(await page.locator('#recording-toggle').textContent(),'Updating recording…');
    assert.equal(await page.locator('#recording-toggle').getAttribute('aria-busy'),'true');
    assert.equal(await page.locator('#recording-toggle').getAttribute('aria-pressed'),'true');
  } finally {release();await page.close();}
});
test('Fluent account theme follows system live and persists explicit choice', async () => {
  const page = await browser.newPage({colorScheme:'light'});
  await fixture(page);
  await page.goto(origin);
  await page.getByRole('button',{name:'Account options',exact:true}).click();
  await page.getByLabel('Theme').selectOption('dark');
  assert.equal(await page.evaluate(()=>getComputedStyle(document.documentElement).colorScheme),'dark');
  assert.equal(await page.evaluate(()=>localStorage.getItem('studio.theme')),'dark');
  await page.getByLabel('Theme').selectOption('system');
  await page.emulateMedia({colorScheme:'dark'});
  assert.equal(await page.evaluate(()=>getComputedStyle(document.documentElement).colorScheme),'dark');
  await page.emulateMedia({colorScheme:'light'});
  assert.equal(await page.evaluate(()=>getComputedStyle(document.documentElement).colorScheme),'light');
  await page.close();
});
before(async () => {
  server = http
    .createServer((req, res) => {
      if (req.url.startsWith("/legacy-fixture")) {
        const source = fs.readFileSync(path.resolve(__dirname, "../../src/Screenshare/ScreenshareViewerPage.cs"), "utf8");
        const template = source.match(/"""\r?\n([\s\S]*?)\r?\n\s*""";/)[1];
        res.writeHead(200, {"Content-Type":"text/html"});
        res.end(template.replaceAll("%NONCE%", "local-fixture")); return;
      }
      if (req.url === "/account-picker-fixture") {
        res.writeHead(200, {"Content-Type":"text/html"});
        res.end("<h1>Choose account fixture</h1>"); return;
      }
      if (req.url.includes("/events")) {
        res.writeHead(200, {
          "Content-Type": "text/event-stream",
          "Cache-Control": "no-cache",
        });
        res.write(": local fixture\n\n");
        const key=new URL(req.url,'http://fixture.invalid').searchParams.get('fixture');
        if(key){fixtureStreams.set(key,res);req.on('close',()=>fixtureStreams.delete(key));}
        return;
      }
      const root = path.resolve(__dirname, "../../src/wwwroot");
      const headersSource=fs.readFileSync(path.resolve(__dirname,'../../src/Frontend/StudioHeaders.cs'),'utf8');
      res.setHeader('Content-Security-Policy',headersSource.match(/const string Csp = "([^"]+)"/)[1]);
      const file = path.join(
        root,
        req.url === "/" ? "index.html" : req.url.split("?")[0],
      );
      if (!file.startsWith(root + path.sep)) {
        res.writeHead(403).end();
        return;
      }
      try {
        const body = fs.readFileSync(file);
        res.setHeader(
          "Content-Type",
          file.endsWith(".js")
            ? "text/javascript"
            : file.endsWith(".css")
              ? "text/css"
              : "text/html",
        );
        res.end(body);
      } catch {
        res.writeHead(404).end();
      }
    })
    .listen(0, "127.0.0.1");
  await new Promise((r) => server.once("listening", r));
  origin = `http://127.0.0.1:${server.address().port}`;
  browser = await chromium.launch({
    headless: true,
    ...(process.env.CHROMIUM_PATH
      ? { executablePath: process.env.CHROMIUM_PATH }
      : {}),
  });
  const original=browser.newPage.bind(browser); browser.newPage=async (...args)=>{const page=await original(...args);page.setDefaultTimeout(6000);return page;};
});
after(async () => {
  await browser?.close();
  await new Promise((r) => server.close(r));
});
for (const width of [1440,390]) test(`Owner verifies release evidence and confirms separately at ${width}px`, async () => {
  const page=await browser.newPage({viewport:{width,height:900}});
  const session={id:'saved-session',sessionKey:'saved-key',status:'unknown',canEnd:true,canVerifyRelease:true};
  const f=await fixture(page,{state:snapshot({session})});
  const writes=[];
  await page.route('**/ui/conversations/conv-1/verify-release',async r=>{
    writes.push(r.request().postDataJSON());
    await r.fulfill({json:{proof:'server-proof',source:'graph-pool-sessionUsage',outcome:'Released',active:0,available:1,observedAt:'2026-11-10T20:00:00Z',canConfirm:true,note:'Studio identity exact-pool GET'}});
  });
  await page.route('**/ui/conversations/conv-1/confirm-release',async r=>{
    writes.push(r.request().postDataJSON());f.setState(snapshot({sequence:2,session:{...session,status:'ended',canEnd:false,canVerifyRelease:false}}));
    await r.fulfill({json:{accepted:true}});
  });
  await page.goto(origin);
  await page.getByRole('button',{name:'Verify Cloud PC release',exact:true}).click();
  await page.getByText('Studio identity exact-pool GET',{exact:false}).waitFor();
  assert.match(await page.locator('#release-evidence').textContent(),/graph-pool-sessionUsage/);
  assert.equal(writes.length,1);
  assert.deepEqual(writes[0],{sessionKey:'saved-key'});
  await page.getByRole('button',{name:'Mark Released',exact:true}).click();
  await page.waitForFunction(()=>document.querySelector('#release-dialog').open===false);
  assert.deepEqual(writes[1],{sessionKey:'saved-key',proof:'server-proof',outcome:'Released'});
  assert.equal(f.calls.filter(c=>c.path.endsWith('/checkout')||c.path.endsWith('/end')).length,0);
  assert.equal(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),true);
  await page.close();
});

test('Release recovery refuses Unverified and erases evidence on access loss', async () => {
  const page=await browser.newPage();
  const f=await fixture(page,{state:snapshot({session:{id:'saved',sessionKey:'key',status:'unknown',canVerifyRelease:true,canEnd:true}})});
  await page.route('**/verify-release',r=>r.fulfill({json:{source:'unavailable',outcome:'Unverified',note:'Studio cannot read CloudPC.Read.All',canConfirm:false}}));
  await page.goto(origin);await page.locator('#verify-release').click();
  await page.getByText('Studio cannot read CloudPC.Read.All',{exact:false}).waitFor();
  assert.equal(await page.locator('#confirm-release').isDisabled(),true);
  await page.route('**/ui/me',r=>r.fulfill({status:401,json:{error:'sign_in_required'}}));await page.locator('#cancel-release').click();await page.locator('#refresh').click();
  await page.locator('#signin').waitFor();
  assert.equal(await page.locator('#release-evidence').textContent(),'');
  assert.equal(f.calls.filter(c=>c.path.endsWith('/confirm-release')).length,0);
  await page.close();
});

for (const width of [1440,390]) test(`Activity panel shows ordered redacted execution and safe copy at ${width}px`, async () => {
  const page = await browser.newPage({viewport:{width,height:1000}});
  const entries = [
    {sequence:1,occurredAt:"2026-11-05T20:01:00Z",source:"server",kind:"SessionRequested",level:"info",text:"Session requested"},
    {sequence:2,occurredAt:"2026-11-05T20:01:02Z",source:"server",kind:"StartSent",level:"info",text:"StartSession sent · one dispatch claimed"},
    {sequence:3,occurredAt:"2026-11-05T20:01:03Z",source:"server",kind:"SessionUnknown",level:"error",text:"Session result: Unknown",detail:"invalid sessionKind [redacted]",errorCode:-32000,category:"session_outcome_unknown",nextStep:"Do not start another session. Copy diagnostics and ask the operator to verify allocation or release."}
  ];
  const f = await fixture(page,{state:snapshot({activity:entries})});
  await page.addInitScript(()=>{ window.copiedDiagnostics=""; Object.defineProperty(navigator,"clipboard",{value:{writeText:async text=>{window.copiedDiagnostics=text}}}); });
  await page.goto(origin);
  // A new error flags the Activity nav item instead of pulling the presenter away from the session.
  await page.locator('#nav-activity-badge').filter({hasText:'1'}).waitFor({state:'attached'});
  await openPage(page,'activity');
  await page.getByText("Session outcome couldn't be confirmed",{exact:true}).waitFor();
  assert.equal(await page.locator('#nav-activity-badge').isHidden(),true);
  assert.match(await page.locator('#activity').textContent(),/Session result: Unknown/);
  assert.equal(await page.locator('#activity time').count(),3);
  assert.match(await page.locator('#activity .activity-error').textContent(),/Do not start another/);
  await page.getByRole('button',{name:'Copy diagnostics',exact:true}).click();
  const copy = await page.evaluate(()=>window.copiedDiagnostics);
  assert.match(copy,/Agent Harness diagnostics/);
  assert.match(copy,/-32000/);
  assert.doesNotMatch(copy,/test-csrf|conv-1|https?:|Bearer/);
  await openPage(page,'session');
  assert.equal(await page.locator('#activity').isVisible(),false);
  await openPage(page,'activity');
  assert.equal(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),true);
  assert.equal(f.calls.filter(c=>c.method!=='GET').length,0);
  if(process.env.UI_SCREENSHOTS) {
    fs.mkdirSync(path.join(__dirname,'artifacts'),{recursive:true});
    await page.locator('#page-activity').screenshot({path:path.join(__dirname,`artifacts/activity-${width}.png`)});
  }
  await page.close();
});
test('Activity SSE updates without a chat sequence change and renders errors as text', async () => {
  const page=await browser.newPage();
  await fixture(page);
  await page.route('**/ui/conversations/conv-1/events?*',r=>r.fulfill({contentType:'text/event-stream',body:'event: activity\ndata: '+JSON.stringify({entries:[{sequence:5,occurredAt:new Date().toISOString(),level:'error',text:'Session result: Unknown <img src=x onerror=alert(1)>',nextStep:'Ask the operator to verify release.'}]})+'\n\n'}));
  await page.goto(origin);
  await page.locator('#activity .activity-error').waitFor({state:'attached'});
  assert.match(await page.locator('#activity').textContent(),/<img/);
  assert.equal(await page.locator('#activity img').count(),0);
  assert.match(await page.locator('#activity').textContent(),/Ask the operator/);
  await page.close();
});
test('Activity explains native disabled Start before a click can fire', async () => {
  const page=await browser.newPage();
  const f=await fixture(page,{me:{authorized:true,csrfToken:'fixture',chatReady:true,conversationId:'conv-1',capabilities:{sessionCheckout:false}}});
  await page.goto(origin);
  await openPage(page,'activity');
  await page.getByText('Start unavailable · sessions disabled',{exact:false}).first().waitFor();
  assert.equal(f.calls.filter(c=>c.method!=='GET').length,0);
  await page.close();
});
test('Activity captures blocked Start checks without sending and clears on access loss', async () => {
  const page=await browser.newPage();
  const f=await fixture(page,{me:{authorized:true,csrfToken:'fixture',chatReady:true,conversationId:'conv-1',capabilities:{sessionCheckout:true}}});
  await page.goto(origin); await page.locator('#start-session:enabled').waitFor();
  await page.evaluate(()=>{window.dispatchEvent(new Event('blur')); const b=document.querySelector('#start-session');b.disabled=false;b.dispatchEvent(new MouseEvent('click'));});
  await openPage(page,'activity');
  await page.getByText('Start blocked · checks did not pass',{exact:false}).waitFor();
  assert.match(await page.locator('#activity').textContent(),/Start clicked/);
  assert.equal(f.calls.filter(c=>c.path.endsWith('/checkout')).length,0);
  await page.route('**/ui/me',r=>r.fulfill({status:401,json:{error:'sign_in_required'}}));
  await page.locator('#refresh').click();
  await page.locator('#session-status').filter({hasText:'Sign in to your workspace'}).waitFor();
  assert.equal(await page.locator('#activity li').count(),0);
  await page.close();
});
test("stale disabled Start remains inert even if the DOM is manually enabled", async () => {
  const page = await browser.newPage();
  const calls = await fixture(page, {me:{authorized:true,csrfToken:"fixture",chatReady:true,conversationId:"conv-1",capabilities:{sessionCheckout:true}}});
  await page.goto(origin);
  await page.locator("#start-session:enabled").waitFor();
  page.on("dialog", dialog=>dialog.accept());
  await page.evaluate(()=>{
    window.dispatchEvent(new Event("blur"));
    const button=document.querySelector("#start-session");
    button.disabled=false;
    button.dispatchEvent(new MouseEvent("click"));
  });
  await page.waitForTimeout(100);
  assert.equal(calls.calls.filter(c=>c.path.endsWith("/checkout")).length,0);
  await page.close();
});
test("focus refreshes capability and stale or hidden Start cannot dispatch", async () => {
  const page = await browser.newPage();
  const me = {authorized:true, csrfToken:"fixture", chatReady:true, conversationId:"conv-1", capabilities:{sessionCheckout:true}};
  const calls = await fixture(page, {me});
  await page.goto(origin);
  await page.locator("#start-session:enabled").waitFor();
  await page.route("**/ui/me", route => route.fulfill({json:{...me,capabilities:{sessionCheckout:false}}}));
  await page.evaluate(() => window.dispatchEvent(new Event("focus")));
  await page.waitForTimeout(200);
  assert.equal(await page.locator("#start-session").isHidden(), true);
  page.on("dialog", dialog => dialog.accept());
  await page.evaluate(() => {
    document.querySelector("#start-session").disabled = false;
    document.querySelector("#start-session").dispatchEvent(new MouseEvent("click"));
  });
  await page.waitForTimeout(100);
  assert.equal(calls.calls.filter(c=>c.path?.endsWith("/checkout")).length,0);
  await page.close();
});
test("workspace uses neutral branding before identity is available", async () => {
  const page = await browser.newPage();
  await page.goto(origin);
  assert.equal(await page.title(), "Agent Harness for Windows 365");
  assert.match(
    await page.getByRole("link", { name: "Agent Harness for Windows 365 home" }).textContent(),
    /Agent Harness for Windows 365/,
  );
  assert.equal(await page.getByRole("heading", { name: "Harness agent", exact: true }).count(), 1);
  assert.doesNotMatch(await page.locator("body").textContent(), /No recording/);
  await page.close();
});
test("signed-in gated workspace renders install name and accurate empty state without writes", async () => {
  const page = await browser.newPage();
  const calls = await fixture(page, { me: { authenticated: true, presenter: "Local presenter", agent: "Research <agent>", capabilities: {chat:false, stream:false} } });
  await page.goto(origin);
  await page.getByText("Presenter sign-in is verified.", {exact:false}).waitFor();
  assert.equal(await page.locator("#title").textContent(), "Research <agent>");
  assert.equal(await page.locator('label[for="message"]').textContent(), "Message Research <agent>");
  assert.match(await page.locator("#stage-detail").textContent(), /Signed in.*not configured/);
  assert.doesNotMatch(await page.locator("#stage-detail").textContent(), /Sign in and connect/);
  assert.doesNotMatch(await page.locator("body").textContent(), /No recording/);
  assert.equal(await page.locator("#message").isDisabled(), true);
  assert.equal(calls.calls.filter(c=>c.method!=="GET").length, 0);
  await page.close();
});
for (const width of [1440,390]) test(`friendly configured agent name labels every conversation surface at ${width}px`, async () => {
  const page = await browser.newPage({ viewport: {width,height:900} });
  await fixture(page, { me: { authenticated:true, authorized:true, displayName:"Presenter", agent:"Research Desk Agent", csrfToken:"fixture", chatReady:true, conversationId:"conv-1" },
    state:snapshot({messages:[{id:"reply",role:"assistant",text:"Ready to help."}]}) });
  await page.goto(origin);
  await page.locator('#message:enabled').waitFor();
  assert.equal(await page.locator('#title').textContent(),'Research Desk Agent');
  assert.equal(await page.locator('.message .who').textContent(),'Research Desk Agent');
  assert.equal(await page.locator('label[for="message"]').textContent(),'Message Research Desk Agent');
  assert.equal(await page.locator('#message').getAttribute('placeholder'),'Ask Research Desk Agent or add direction…');
  assert.doesNotMatch(await page.locator('body').textContent(), /[a-f0-9]{32}/);
  assert.equal(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),true);
  await page.close();
});
test("session Start is flag-gated, explicitly confirmed and never replayed on refresh", async () => {
  const page = await browser.newPage();
  const calls = await fixture(page, { me: { authorized:true, csrfToken:"fixture", chatReady:true, conversationId:"conv-1", capabilities:{sessionCheckout:true} } });
  let starts = 0;
  await page.route("**/ui/conversations/conv-1/checkout", async route => {
    starts++;
    assert.equal(route.request().method(), "POST");
    assert.ok(route.request().headers()["idempotency-key"]);
    await route.fulfill({ json: {accepted:true} });
  });
  await page.goto(origin);
  await page.locator("#start-session:enabled").waitFor();
  assert.equal(starts, 0);
  page.once("dialog", dialog => dialog.accept());
  await page.locator("#start-session").click();
  await page.waitForTimeout(100);
  assert.equal(starts, 1);
  const execution = await page.locator('#activity').textContent();
  assert.match(execution,/Start clicked/);
  assert.match(execution,/Start checks passed/);
  assert.match(execution,/Start request sent/);
  assert.match(execution,/Start response received · HTTP 200/);
  assert.doesNotMatch(execution,/fixture|conv-1|idempotency-key/);
  await page.reload();
  await page.locator("#start-session:enabled").waitFor();
  assert.equal(starts, 1);
  await page.close();
});
test("chat-only capability makes the disabled checkout boundary visible", async () => {
  const page = await browser.newPage();
  const calls = await fixture(page, { me: { authorized: true, displayName: "Local presenter", agent: "Studio agent", csrfToken: "fixture-csrf", chatReady: true, conversationId: "conv-1", capabilities: {chat:true, stream:false, chatEvents:true, sessionCheckout:false} } });
  await page.goto(origin);
  await page.getByText("Cloud PC checkout is disabled pending approval.", {exact:false}).waitFor();
  await page.locator('#message:enabled').waitFor();
  assert.equal(await page.locator("#message").isDisabled(), false);
  assert.equal(await page.locator("#stop").isDisabled(), true);
  assert.equal(await page.locator("#watch").isDisabled(), true);
  assert.equal(calls.calls.filter(c=>c.method!=="GET").length, 0);
  await page.close();
});
test("missing BFF fails closed, has no fabricated chat and fits a 390px screen", async () => {
  const page = await browser.newPage({ viewport: { width: 390, height: 844 } });
  await page.goto(origin);
  await page
    .locator('#connection-title').filter({hasText:'Browser connection unavailable'}).waitFor({state:'attached'});
  assert.equal(
    await page
      .getByRole("button", { name: "Send message", exact: true })
      .isDisabled(),
    true,
  );
  assert.equal(await page.locator("#messages .message").count(), 0);
  assert.equal(
    await page.evaluate(
      () => document.documentElement.scrollWidth <= innerWidth,
    ),
    true,
  );
  await page.getByRole("tab", { name: "Live view", exact: true }).click();
  await page.getByText("No live connection", { exact: true }).waitFor();
  assert.equal(await page.locator("iframe,video").count(), 0);
  await page.close();
});

for (const width of [1440, 390]) for (const action of ["logout", "switch-account"]) {
  test(`${action} header action posts CSRF and leaves the signed-in workspace at ${width}px`, async () => {
    const page = await browser.newPage({ viewport: { width, height: 900 } });
    const me = { authorized: true, authenticated: true, displayName: "Local presenter", csrfToken: "fixture-account-csrf", chatReady: true, conversationId: "conv-1" };
    await fixture(page, { me });
    let signedIn = true, posts = 0, postedOrigin;
    await page.route("**/ui/me", route => signedIn ? route.fulfill({ json: me }) : route.fulfill({ status: 401, json: {} }));
    await page.route(`**/ui/${action}`, async route => {
      assert.equal(route.request().method(), "POST");
      postedOrigin = route.request().headers().origin;
      assert.equal(new URLSearchParams(route.request().postData()).get("__RequestVerificationToken"), me.csrfToken);
      posts++; signedIn = false;
      await route.fulfill({ status: 302, headers: { Location: action === "logout" ? "/" : "/account-picker-fixture" } });
    });
    await page.route("**/account-picker-fixture", route => route.fulfill({ contentType: "text/html", body: "<h1>Choose account fixture</h1>" }));
    await page.goto(origin);
    await page.getByRole('button',{name:'Account options',exact:true}).click();
    await page.getByRole("button", { name: "Sign out", exact: true }).waitFor();
    assert.equal(await page.getByRole("button", { name: "Switch account", exact: true }).isVisible(), true);
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);
    await page.getByRole("button", { name: action === "logout" ? "Sign out" : "Switch account", exact: true }).click();
    if (action === "switch-account") {
      await page.waitForURL("**/account-picker-fixture");
      await page.goto(origin);
    }
    await page.locator("#signin").waitFor({ state: "visible" });
    assert.equal(posts, 1);
    assert.equal(postedOrigin, origin, "native account exit must retain exact Origin");
    assert.equal(await page.getByRole("button", { name: "Sign out", exact: true }).isVisible(), false);
    assert.equal(await page.locator("#message").isDisabled(), true);
    await page.close();
  });
}
for (const width of [1440, 390]) for (const auth of ["anonymous", "denied", "allowed"]) {
  test(`auth state ${auth} has an accurate account and inactive-session UI at ${width}px`, async () => {
    const page = await browser.newPage({ viewport: { width, height: 900 } });
    const errors = [], calls = [];
    page.on("pageerror", e => errors.push(e.message));
    await fixture(page, { me: { authenticated: true, authorized: true, displayName: "presenter@example.invalid", csrfToken: "fixture-csrf", chatReady: true, conversationId: "conv-1", capabilities: { sessionCheckout: false } } });
    if (auth !== "allowed") await page.route("**/ui/**", route => {
      calls.push(route.request().url());
      return route.fulfill({ status: auth === "anonymous" ? 401 : 403, json: auth === "anonymous" ? {} : {
        authenticated: true, authorized: false, error: "presenter_denied",
        displayName: "denied-long-account-name@example.invalid", csrfToken: "denied-csrf",
        capabilities: { chat: false, stream: false, sessionCheckout: false }
      } });
    });
    await page.goto(origin);
    await page.waitForFunction(() => !document.getElementById("refresh").disabled);
    assert.equal(await page.locator("#signin").isVisible(), auth === "anonymous");
    if(auth!=='anonymous') await page.getByRole('button',{name:'Account options',exact:true}).click();
    assert.equal(await page.locator("#account-actions").isVisible(), auth !== "anonymous");
    if (auth === "denied") {
      assert.equal(await page.locator("#presenter").textContent(), "denied-long-account-name@example.invalid");
      assert.equal(await page.locator("#connection-title").textContent(), "Presenter access denied");
      assert.equal(await page.locator("#denied-switch").isVisible(), true);
      assert.match(await page.locator("#denied-switch").getAttribute("class"), /primary/);
      assert.match(await page.locator("#composer-context").textContent(), /not authorized.*Switch account/);
      assert.equal(calls.length, 1, "denied users must not open conversation/SSE/viewer endpoints");
    }
    await page.keyboard.press('Escape');
    if (width === 390) await page.getByRole("tab", { name: "Live view", exact: true }).click();
    for (const id of ["stop", "watch", "stop-viewing"]) {
      assert.equal(await page.locator(`#${id}`).isDisabled(), true);
      assert.equal(await page.locator(`#${id}`).isVisible(), false, `${id} must not look actionable without a session`);
    }
    const detail = await page.locator("#stage-detail").textContent();
    assert.match(detail, auth === "anonymous" ? /Sign in with Microsoft/ : auth === "denied" ? /not authorized.*Switch account/ : /checkout is disabled/);
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);
    assert.deepEqual(errors, []);
    if (process.env.UI_SCREENSHOTS) {
      fs.mkdirSync(path.join(__dirname, "artifacts"), { recursive: true });
      await page.screenshot({path:path.join(__dirname, `artifacts/auth-${auth}-${width}.png`), fullPage:true});
    }
    await page.close();
  });
}
for (const width of [1440, 390]) for (const action of ["header-switch", "panel-switch", "logout"]) {
  test(`denied account ${action} posts account-exit CSRF at ${width}px`, async () => {
    const page = await browser.newPage({ viewport: { width, height: 900 } });
    await page.route("**/ui/me", r => r.fulfill({ status: 403, json: {
      authenticated:true, authorized:false, error:"presenter_denied", displayName:"denied@example.invalid", csrfToken:"denied-csrf"
    } }));
    let posts = 0, postedOrigin;
    await page.route(`**/ui/${action === "logout" ? "logout" : "switch-account"}`, r => {
      assert.equal(r.request().method(), "POST");
      postedOrigin = r.request().headers().origin;
      assert.equal(new URLSearchParams(r.request().postData()).get("__RequestVerificationToken"), "denied-csrf");
      posts++;
      return r.fulfill({status:302, headers:{Location:"/account-picker-fixture"}});
    });
    await page.goto(origin);
    if(action!=='panel-switch') await page.getByRole('button',{name:'Account options',exact:true}).click();
    const control = page.locator(action === "panel-switch" ? "#denied-switch" : `#account-actions button[formaction='/ui/${action === "logout" ? "logout" : "switch-account"}']`);
    await control.waitFor({ timeout: 3000 });
    await control.click();
    await page.waitForURL("**/account-picker-fixture");
    assert.equal(posts, 1);
    assert.equal(postedOrigin, origin, "denied account exit must retain exact Origin");
    await page.close();
  });
}
test("legacy viewer controls require a connected session and stay locked after teardown", async () => {
  const page = await browser.newPage();
  await page.route("**/api/screenshare/session", r => r.fulfill({ json: {
    computerUrl:"https://fixture.invalid/?api-version=v1", viewerUrl:origin + "/fixture-sdk", ariToken:"fixture-only", mode:"interactive"
  } }));
  await page.route("**/api/screenshare/state", r => r.fulfill({json:{directive:"continue"}}));
  await page.route("**/fixture-sdk/screenshare-embed.js", r => r.fulfill({contentType:"text/javascript", body:`
    window.ScreenShareViewer = class {
      on(name, fn) { if(name === 'statusChanged') window.fixtureStatus = fn; else window.fixtureError = fn; }
      async connect() { window.fixtureStatus('connecting'); }
      stop() {} takeControl() {} releaseControl() {}
    };` }));
  await page.goto(origin + "/legacy-fixture?ticket=fixture");
  await page.waitForFunction(() => !!window.fixtureStatus);
  for (const status of ["connecting", "idle", "unknown", "error"]) {
    await page.evaluate(status => window.fixtureStatus(status), status);
    for (const id of ["takeBtn", "releaseBtn", "stopBtn"]) assert.equal(await page.locator(`#${id}`).isDisabled(), true, `${id} on ${status}`);
  }
  await page.evaluate(() => window.fixtureStatus('connected'));
  assert.equal(await page.locator('#takeBtn').isEnabled(), true);
  assert.equal(await page.locator('#stopBtn').isEnabled(), true);
  assert.equal(await page.locator('#releaseBtn').isDisabled(), true);
  await page.evaluate(() => window.fixtureStatus('controlling'));
  assert.equal(await page.locator('#releaseBtn').isEnabled(), true);
  assert.equal(await page.locator('#takeBtn').isDisabled(), true);
  await page.evaluate(() => window.fixtureError('UNKNOWN', 'fixture error'));
  for (const id of ["takeBtn", "releaseBtn", "stopBtn"]) assert.equal(await page.locator(`#${id}`).isDisabled(), true);
  await page.evaluate(() => { window.fixtureStatus('disconnected'); window.fixtureStatus('connected'); });
  for (const id of ["takeBtn", "releaseBtn", "stopBtn"]) assert.equal(await page.locator(`#${id}`).isDisabled(), true);
  await page.close();
});
test("legacy missing or expired ticket cannot enable viewer controls", async () => {
  const page = await browser.newPage();
  await page.route("**/api/screenshare/session", r => r.fulfill({status:410,json:{}}));
  for (const query of ["", "?ticket=expired"]) {
    await page.goto(origin + "/legacy-fixture" + query);
    await page.locator('#panel').waitFor();
    for (const id of ["takeBtn", "releaseBtn", "stopBtn"]) assert.equal(await page.locator(`#${id}`).isDisabled(), true);
  }
  await page.close();
});
const framePng = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a5h8AAAAASUVORK5CYII=', 'base64');
test("saved-session snapshot viewer decodes fresh PNGs, refreshes, and Stop viewing makes no End call", async () => {
  const page = await browser.newPage();
  const f = await fixture(page, { state:snapshot({session:{...readySession,viewerKind:'png'},viewerReady:true}) });
  let captures = 0;
  await page.route('**/ui/conversations/conv-1/frame', route => {
    assert.equal(route.request().method(),'POST');
    assert.equal(route.request().headers()['x-csrf-token'],'test-csrf');
    assert.deepEqual(route.request().postDataJSON(), {sessionId:'pc-1'});
    captures++;
    return route.fulfill({contentType:'image/png',headers:{'X-Frame-Captured-At':new Date().toISOString(),'Cache-Control':'no-store'},body:framePng});
  });
  await page.goto(origin);
  await page.locator('#watch:enabled').waitFor(); await page.locator('#watch').click();
  await page.getByText('Live · snapshots · view only',{exact:true}).waitFor();
  assert.equal(await page.locator('#viewer-host img').evaluate(i=>i.naturalWidth),1);
  await page.waitForFunction(()=>Number(document.querySelector('#viewer-host img')?.dataset.frameNumber)>=2);
  assert.ok(captures>=2);
  await page.locator('#stop-viewing').click();
  assert.equal(await page.locator('#viewer-host img').count(),0);
  const stopped = captures; await page.waitForTimeout(3300); assert.equal(captures,stopped);
  assert.equal(f.calls.filter(c=>c.path.endsWith('/end')||c.path.endsWith('/checkout')||c.path.endsWith('/viewer-ticket')).length,0);
  assert.equal(await page.locator('iframe,video').count(),0);
  await page.close();
});
for (const status of [429,502,503]) test(`snapshot viewer recovers transient ${status} during a desktop turn without replay`, async () => {
  const page = await browser.newPage();
  const f = await fixture(page, { state:snapshot({session:{...readySession,viewerKind:'png'},viewerReady:true}) });
  let captures = 0;
  await page.route('**/ui/conversations/conv-1/frame', route => {
    captures++;
    if(captures===2) return route.fulfill({status,json:{error:'frame_unavailable'}});
    return route.fulfill({contentType:'image/png',headers:{'X-Frame-Captured-At':new Date().toISOString()},body:framePng});
  });
  await page.goto(origin); await page.locator('#watch:enabled').waitFor(); await page.locator('#watch').click();
  await page.getByText('Live · snapshots · view only',{exact:true}).waitFor();
  await page.waitForFunction(()=>Number(document.querySelector('#viewer-host img')?.dataset.frameNumber)>=2,{},{timeout:10000});
  assert.equal(await page.getByText('Live · snapshots · view only',{exact:true}).count(),1);
  assert.ok(captures>=3);
  assert.equal(f.calls.filter(c=>c.path.endsWith('/end')||c.path.endsWith('/checkout')||c.path.endsWith('/input')).length,0);
  await page.close();
});
test('snapshot viewer survives a full desktop-tool busy window with read-only retries', async () => {
  const page = await browser.newPage();
  const f = await fixture(page,{state:snapshot({session:{...readySession,viewerKind:'png'},viewerReady:true})});
  let captures=0;
  await page.route('**/ui/conversations/conv-1/frame',route=>{
    captures++;
    if(captures>=2 && captures<=5) return route.fulfill({status:429,json:{error:'frame_rate_limited'}});
    return route.fulfill({contentType:'image/png',headers:{'X-Frame-Captured-At':new Date().toISOString()},body:framePng});
  });
  await page.goto(origin); await page.locator('#watch:enabled').waitFor(); await page.locator('#watch').click();
  await page.getByText('Live · snapshots · view only',{exact:true}).waitFor();
  await page.waitForFunction(()=>Number(document.querySelector('#viewer-host img')?.dataset.frameNumber)>=2,{},{timeout:20000});
  assert.equal(captures,6);
  assert.equal(f.calls.filter(c=>c.path.endsWith('/input')||c.path.endsWith('/turns')||c.path.endsWith('/checkout')||c.path.endsWith('/end')).length,0);
  await page.close();
});
test("snapshot viewer drops pixels when watch permission is revoked on a still-Ready session", async () => {
  const page = await browser.newPage();
  const f = await fixture(page,{liveEvents:true,state:snapshot({session:{...readySession,viewerKind:'png'},viewerReady:true})});
  await page.route('**/ui/conversations/conv-1/frame',r=>r.fulfill({contentType:'image/png',headers:{'X-Frame-Captured-At':new Date().toISOString()},body:framePng}));
  await page.goto(origin); await page.locator('#watch:enabled').waitFor(); await page.locator('#watch').click();
  await page.getByText('Live · snapshots · view only',{exact:true}).waitFor();
  // Session updates arrive even at the same chat sequence, without an HTTP poll.
  f.pushSession(snapshot({sequence:1,session:{...readySession,viewerKind:'png',canWatch:false},viewerReady:true}));
  await page.locator('#viewer-host').waitFor({state:'hidden',timeout:6000});
  assert.equal(await page.locator('#viewer-host img').count(),0);
  await page.close();
});
test("snapshot viewer refuses stale frame receipts and removes pixels after capture failure", async () => {
  for (const stale of [true,false]) {
    const page = await browser.newPage();
    await fixture(page,{state:snapshot({session:{...readySession,viewerKind:'png'},viewerReady:true})});
    let captures=0;
    await page.route('**/ui/conversations/conv-1/frame', route => {
      captures++;
      if(!stale && captures>1) return route.fulfill({status:403,json:{error:'presenter_denied'}});
      return route.fulfill({contentType:'image/png',headers:{'X-Frame-Captured-At':new Date(Date.now()-(stale?60000:0)).toISOString()},body:framePng});
    });
    await page.goto(origin); await page.locator('#watch:enabled').waitFor(); await page.locator('#watch').click();
    if(!stale) await page.getByText('Live · snapshots · view only',{exact:true}).waitFor();
    if(stale) await page.locator('#error:not([hidden])').waitFor();
    else await page.locator('#connection-title').filter({hasText:'Presenter access denied'}).waitFor({state:'attached'});
    assert.equal(await page.locator('#viewer-host img').count(),0);
    assert.equal(await page.getByText('Live · snapshots · view only',{exact:true}).count(),0);
    await page.close();
  }
});
test('Snapshot human clicks respect contain letterboxing and never act on the margins', async () => {
  const page=await browser.newPage({viewport:{width:1440,height:1000}});
  let current=snapshot({session:{...readySession,viewerKind:'png',controlOwner:'human',controlReady:true},viewerReady:true});
  await fixture(page,{state:current});
  await page.route('**/ui/conversations/conv-1/frame',r=>r.fulfill({contentType:'image/png',headers:{'X-Frame-Captured-At':new Date().toISOString()},body:framePng}));
  const inputs=[];
  await page.route('**/ui/conversations/conv-1/input',r=>{inputs.push(r.request().postDataJSON());return r.fulfill({json:{accepted:true}})});
  await page.goto(origin);await page.locator('#watch:enabled').waitFor();await page.locator('#watch').click();
  await page.locator('#viewer-host img').waitFor();
  const r=await page.locator('#viewer-host img').boundingBox();
  // Fixture is square in a wide stage: the left gutter is not Cloud PC content.
  await page.mouse.click(r.x+1,r.y+r.height/2);await page.waitForTimeout(100);
  assert.equal(inputs.length,0);
  await page.mouse.click(r.x+r.width/2,r.y+r.height/2);await page.waitForTimeout(100);
  assert.equal(inputs.length,1);assert.equal(inputs[0].tool,'click');
  await page.close();
});
test('Take control drains agent then enables human input; Return requires a fresh agent turn', async () => {
  const page = await browser.newPage();
  let current = snapshot({session:{...readySession,viewerKind:'png',controlOwner:'agent',controlReady:true},viewerReady:true});
  const f = await fixture(page,{state:current});
  await page.route('**/ui/conversations/conv-1/control', async r => {
    current = {...current,sequence:current.sequence+1,session:{...current.session,controlOwner:r.request().postDataJSON().controlOwner}};
    f.setState(current); await r.fulfill({json:{accepted:true,session:current.session}});
  });
  const inputs=[];
  await page.route('**/ui/conversations/conv-1/input',r=>{inputs.push(r.request().postDataJSON());return r.fulfill({json:{accepted:true}})});
  await page.goto(origin);
  await page.getByRole('button',{name:'Take control',exact:true}).waitFor({timeout:3000});
  await page.getByRole('button',{name:'Take control',exact:true}).click();
  await page.getByText('You have control · Agent paused',{exact:true}).waitFor();
  assert.equal(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),true);
  if(process.env.UI_SCREENSHOTS) await page.screenshot({path:path.join(process.env.UI_SCREENSHOTS,'m7-takeover.png'),fullPage:true});
  await page.getByLabel('Text to type on Cloud PC').fill('human edit');
  await page.getByRole('button',{name:'Type on Cloud PC',exact:true}).click();
  assert.equal(inputs.length,1); assert.equal(inputs[0].arguments.text,'human edit');
  await page.getByRole('button',{name:'Return control',exact:true}).click();
  await page.getByText('Agent in control',{exact:true}).waitFor();
  assert.equal(await page.getByLabel('Text to type on Cloud PC').isVisible(),false);
  assert.equal(f.calls.filter(c=>c.path.endsWith('/checkout')).length,0);
  await page.close();
});
for (const width of [1440,390]) test(`Recording toggle is on by default, pauses and downloads only by authenticated POST at ${width}px`, async () => {
  const page=await browser.newPage({viewport:{width,height:1000}});
  const key='e7c06127-fbc8-4a87-829b-4fc25d93f5c0';
  const state=snapshot({session:{id:'pc-1',status:'ready',canWatch:true,recordingId:key,recordingOn:true},viewerReady:true});
  await fixture(page,{state,me:{authorized:true,csrfToken:'test-csrf',chatReady:true,conversationId:'conv-1',capabilities:{sessionCheckout:true}}});
  let on=true;const writes=[];
  await page.route('**/ui/recordings**',async r=>{
    const req=r.request();const p=new URL(req.url()).pathname;
    if(req.method()!=='GET') writes.push({p,method:req.method(),headers:req.headers(),body:req.postDataJSON()});
    if(p.endsWith('/toggle')) { on=req.postDataJSON().on;state.session.recordingOn=on;return r.fulfill({json:{on}}); }
    if(p.endsWith('/timeline')) return r.fulfill({contentType:'application/json',headers:{'Content-Disposition':'attachment; filename="fixture.json"'},body:'{"events":[]}'});
    if(req.method()==='DELETE') return r.fulfill({status:204});
    return r.fulfill({json:{recordings:[{id:key,startedAt:'2026-11-09T01:00:00Z',durationSeconds:10,sizeBytes:2048,on,ended:!on,mp4Ready:!on}],warning:'Recording disk cap reached; oldest recordings deleted.'}});
  });
  await page.goto(origin);
  if(width===390) await page.getByRole('tab',{name:'Live view',exact:true}).click();
  await page.getByRole('button',{name:'● Recording',exact:true}).waitFor();
  await page.getByRole('button',{name:'● Recording',exact:true}).click();
  await page.getByRole('button',{name:'Recording off',exact:true}).waitFor();
  await openPage(page,'recordings');
  await page.getByText('Recording disk cap reached',{exact:false}).waitFor();
  const download=page.waitForEvent('download');
  await page.getByRole('button',{name:'Download timeline',exact:true}).click();await download;
  assert.equal(writes[0].body.on,false);assert.equal(writes.at(-1).method,'POST');
  assert.equal(writes.at(-1).headers['x-csrf-token'],'test-csrf');
  assert.equal(await page.locator('#recordings a').count(),0);
  assert.equal(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),true);
  if(process.env.UI_SCREENSHOTS) await page.screenshot({path:path.join(process.env.UI_SCREENSHOTS,`recording-${width}.png`)});
  await page.close();
});
test('Saved prompts insert safely and slash picker does not run on click', async () => {
  const page = await browser.newPage();
  const f = await fixture(page);
  await page.route('**/ui/profile', r => r.fulfill({json:{theme:'system',autoStart:false,idleMinutes:15,version:0,prompts:[{id:'demo',title:'Demo prompt',text:'Describe this desktop'}]}}));
  await page.goto(origin);
  await page.getByRole('button',{name:'Demo prompt',exact:true}).click();
  assert.equal(await page.locator('#message').inputValue(),'Describe this desktop');
  assert.equal(f.calls.filter(c=>c.path.endsWith('/turns')).length,0);
  await page.locator('#message').fill('/');
  await page.locator('#prompt-picker').waitFor();
  await page.locator('#message').press('Enter');
  assert.equal(await page.locator('#message').inputValue(),'Describe this desktop');
  assert.equal(f.calls.filter(c=>c.path.endsWith('/turns')).length,0);
  await page.close();
});
test('First message auto-start double-send reserves once and waits for Live', async () => {
 const page=await browser.newPage();
 const f=await fixture(page,{me:{authorized:true,displayName:'Presenter',csrfToken:'test-csrf',chatReady:true,conversationId:'conv-1',capabilities:{sessionCheckout:true}}});
 await page.route('**/ui/profile',r=>r.fulfill({json:{theme:'system',autoStart:true,idleMinutes:15,prompts:[],version:0}}));
 let starts=0;
 await page.route('**/checkout',async r=>{starts++;await new Promise(r=>setTimeout(r,200));f.setState(snapshot({sequence:2,session:{id:'pc-1',status:'acquiring',canEnd:true}}));await r.fulfill({status:202,json:{accepted:true}});setTimeout(()=>f.setState(snapshot({sequence:3,session:{id:'pc-1',status:'ready',canEnd:true,controlOwner:'agent'}})),300);});
 await page.goto(origin);await page.locator('#message:enabled').waitFor();await page.waitForTimeout(100);
 await page.locator('#message').fill('Describe desktop');
 await page.evaluate(()=>{document.querySelector('#composer').requestSubmit();document.querySelector('#composer').requestSubmit();});
 await page.getByText('Starting your Cloud PC… (~30 s)',{exact:true}).waitFor();
 await page.waitForFunction(()=>document.querySelector('#message').value==='');
 assert.equal(starts,1);assert.equal(f.calls.filter(c=>c.path.endsWith('/turns')).length,1);
 await page.close();
});
function snapshot(overrides = {}) {
  return {
    id: "conv-1",
    sequence: 1,
    occurredAt: new Date().toISOString(),
    transportReady: true,
    canSend: true,
    messages: [],
    turn: null,
    session: null,
    submissions: [],
    ...overrides,
  };
}
async function fixture(page, options = {}) {
  const calls = [];
  const streamKey = crypto.randomUUID();
  let current = options.state || snapshot();
  let profile = {theme:'system',autoStart:false,idleMinutes:15,prompts:[],version:0};
  await page.route("**/ui/**", async (route) => {
    const req = route.request(),
      url = new URL(req.url()),
      method = req.method();
    calls.push({
      path: url.pathname,
      method,
      body: req.postDataJSON(),
      headers: req.headers(),
    });
    if (url.pathname === "/ui/me")
      return route.fulfill({
        json: options.me || {
          authorized: true,
          displayName: "Local presenter",
          csrfToken: "test-csrf",
          chatReady: true,
          conversationId: "conv-1",
        },
      });
    if (url.pathname === '/ui/profile') { if(method==='PUT') profile={...req.postDataJSON(),version:profile.version+1}; return route.fulfill({json:profile}); }
    if (url.pathname === '/ui/profile/account') return route.fulfill({json:{displayName:'Local presenter',upn:'presenter@example.invalid',organization:'Fixture organization'}});
    if (url.pathname === '/ui/profile/photo') return route.fulfill({status:204});
    if (url.pathname === "/ui/activity") return route.fulfill({json:{entries:current.activity || []}});
    if (url.pathname.endsWith("/events"))
      return options.event || options.events
        ? route.fulfill({
            contentType: "text/event-stream",
            body: (options.events || [options.event])
              .map(
                (event) => `event: state\ndata: ${JSON.stringify(event)}\n\n`,
              )
              .join(""),
          })
        : route.continue(options.liveEvents ? {url:req.url()+'&fixture='+streamKey} : {});
    if (url.pathname.endsWith("/viewer-ticket"))
      return route.fulfill({
        json: options.ticket || {
          ticket: "local-fixture-ticket",
          sessionId: "pc-1",
          expiresAt: new Date(Date.now() + 60000).toISOString(),
        },
      });
    if (method === "GET") return route.fulfill({ json: current });
    if (url.pathname.endsWith("/turns")) {
      if (options.onTurn) return options.onTurn(route, req);
      return route.fulfill({
        status: 202,
        json: {
          turnId: "turn-1",
          clientRequestId: req.postDataJSON().clientRequestId,
        },
      });
    }
    if (url.pathname.endsWith("/end")) {
      current = snapshot({
        sequence: 2,
        session: { id: "pc-1", status: "ending", canEnd: true },
      });
      return route.fulfill({ status: 202, json: { accepted: true } });
    }
    return route.fulfill({ status: 404, json: { error: "unavailable" } });
  });
  await page.route("**/native-viewer.js", route =>
    options.adapterMissing
      ? route.fulfill({ status: 404, body: "not configured" })
      : route.fulfill({
          contentType: "text/javascript",
          body: `export async function connect({element,onStatus,signal}) { const node=document.createElement('p');node.textContent='Local fixture frame';element.append(node);onStatus({state:'${options.noFrame ? "connecting" : "connected"}',frameObserved:false});return {disconnect(){element.replaceChildren();}}; }`,
        }),
  );
  return {
    calls,
    setState: (state) => {
      current = state;
    },
    pushSession: state => {
      current=state;
      const stream=fixtureStreams.get(streamKey);assert.ok(stream,'real fixture SSE must be connected');
      stream.write('event: session\ndata: '+JSON.stringify(state)+'\n\n');
    },
  };
}
test("shipped native SDK failure automatically falls back to honestly labeled snapshots", async () => {
  const page=await browser.newPage();const logs=[];page.on("console",msg=>logs.push(msg.text()));
  const f=await fixture(page,{state:snapshot({session:readySession,viewerReady:true})});
  await page.route("**/native-viewer.js",r=>r.continue());
  await page.route("**/vendor/screenshare-embed-1.0.0.js",r=>r.abort());
  const png=Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVQIHWP4z8DwHwAFgAI/ScLbtAAAAABJRU5ErkJggg==','base64');
  await page.route("**/frame",r=>r.fulfill({contentType:"image/png",headers:{"X-Frame-Captured-At":new Date().toISOString()},body:png}));
  await page.goto(origin);await page.locator("#watch:enabled").waitFor();await page.locator("#watch").click();
  await page.getByText("Snapshots · native video unavailable · sdk_load_failed · refresh every 3 seconds",{exact:true}).waitFor();
  assert.equal(await page.locator("#viewer-host img").count(),1);
  assert.equal(f.calls.filter(c=>c.path.endsWith("/checkout")||c.path.endsWith("/end")).length,0);
  assert.equal(await page.evaluate(()=>localStorage.length+sessionStorage.length),0);
  assert.equal(logs.some(s=>s.includes("local-fixture-ticket")),false);
  await page.close();
});


test('native pause progress and ambiguity offer retry hand-back and reconnect without replay',async()=>{
 const page=await browser.newPage();let session={...readySession,controlOwner:'agent',controlReady:true};const f=await fixture(page,{state:snapshot({session,viewerReady:true})});
 await page.route('**/native-viewer.js',r=>r.fulfill({contentType:'text/javascript',body:`export async function connect({onStatus}){onStatus({state:'connected',native:true});return{kind:'native',controlReady:true,recoveryReady:true,disconnect(){},async changeControl(owner){if(owner==='human'){onStatus({state:'pausing',elapsedSeconds:11,native:true});await new Promise(r=>setTimeout(r,100));throw Error('Control outcome ambiguous. Agent remains paused.');}}}}`}));
 await page.goto(origin);await page.locator('#watch:enabled').waitFor();await page.locator('#watch').click();await page.locator('#take-control:enabled').waitFor();await page.locator('#take-control').click();
 await page.getByText('Pausing agent — waiting for the current action to finish (11 s)',{exact:true}).waitFor();
 await page.getByRole('alert').waitFor();await page.getByRole('button',{name:'Retry take control',exact:true}).waitFor();await page.getByRole('button',{name:'Hand back (release)',exact:true}).waitFor();await page.getByRole('button',{name:'Reconnect viewer',exact:true}).waitFor();
 if(process.env.UI_SCREENSHOTS)await page.screenshot({path:path.join(process.env.UI_SCREENSHOTS,'m8-recovery.png')});
 assert.equal(await page.locator('#message').isDisabled(),true);
 await page.getByRole('button',{name:'Hand back (release)',exact:true}).click();await page.locator('#message:enabled').waitFor();
 assert.equal(f.calls.filter(c=>c.path.endsWith('/turns')||c.path.endsWith('/checkout')).length,0);await page.close();
});
test('ambiguous native return blocks fresh agent instructions even if a late snapshot says agent',async()=>{
 const page=await browser.newPage();const f=await fixture(page,{state:snapshot({session:{...readySession,controlOwner:'human',controlReady:true},viewerReady:true})});
 await page.route('**/native-viewer.js',r=>r.fulfill({contentType:'text/javascript',body:`export async function connect({onStatus}){onStatus({state:'connected',native:true});return{kind:'native',controlReady:true,disconnect(){},async changeControl(){throw Error('Control outcome ambiguous. End the session.');}}}`}));
 await page.goto(origin);await page.locator('#watch:enabled').waitFor();await page.locator('#watch').click();await page.locator('#return-control:enabled').waitFor();await page.locator('#return-control').click();await page.getByRole('alert').waitFor();
 f.setState(snapshot({sequence:2,session:{...readySession,controlOwner:'agent',controlReady:true},viewerReady:true}));await page.locator('#refresh').click();await page.waitForTimeout(100);assert.equal(await page.locator('#message').isDisabled(),true);assert.equal(f.calls.filter(c=>c.path.endsWith('/turns')).length,0);await page.close();
});

test('tampered native wrapper fails browser SRI before credential redemption',async()=>{
 const page=await browser.newPage();const f=await fixture(page,{state:snapshot({session:{...readySession,nativeViewerBound:false},viewerReady:true})});
 await page.route('**/native-viewer.js',r=>r.continue());
 const sdk=fs.readFileSync(path.resolve(__dirname,'../../src/wwwroot/vendor/screenshare-embed-1.0.0.js'),'utf8');
 await page.route('**/vendor/screenshare-embed-1.0.0.js',r=>r.fulfill({contentType:'text/javascript',body:sdk+'\n// intentional integrity sabotage\n'}));
 await page.route('**/frame',r=>r.fulfill({contentType:'image/png',headers:{'X-Frame-Captured-At':new Date().toISOString()},body:framePng}));
 await page.goto(origin);await page.locator('#watch:enabled').waitFor();await page.locator('#watch').click();await page.locator('#viewer-host img').waitFor();
 assert.match(await page.locator('#view-status').textContent(),/sdk_load_failed/);assert.equal(await page.evaluate(()=>typeof window.ScreenShareViewer),'undefined');assert.equal(f.calls.some(c=>c.path.endsWith('/viewer-redeem')),false);await page.close();
});

test('snapshot fallback cannot bypass a still-bound native human-control outcome',async()=>{
 const page=await browser.newPage();const f=await fixture(page,{state:snapshot({session:{...readySession,nativeViewerBound:true,controlOwner:'human',controlReady:true},viewerReady:true})});
 await page.route('**/native-viewer.js',r=>r.fulfill({contentType:'text/javascript',body:`export async function connect(){throw Error('fixture failure');}`}));
 await page.route('**/frame',r=>r.fulfill({contentType:'image/png',headers:{'X-Frame-Captured-At':new Date().toISOString()},body:framePng}));
 await page.goto(origin);await page.locator('#watch:enabled').waitFor();await page.locator('#watch').click();await page.locator('#viewer-host img').waitFor();
 assert.equal(await page.locator('#take-control').isHidden(),true);assert.equal(await page.locator('#return-control').isHidden(),true);assert.equal(await page.locator('#human-input').isHidden(),true);
 await page.evaluate(()=>{document.querySelector('#human-text').value='fixture';document.querySelector('#human-input').dispatchEvent(new Event('submit',{cancelable:true}));});await page.waitForTimeout(80);
 assert.equal(f.calls.some(c=>c.path.endsWith('/input')||c.path.endsWith('/control')),false);assert.equal(await page.locator('#message').isDisabled(),true);await page.close();
});

test('blocked native iframe reports csp_blocked without exposing issuer metadata',async()=>{
 const page=await browser.newPage();await fixture(page,{state:snapshot({session:{...readySession,nativeViewerBound:false},viewerReady:true})});
 await page.route('**/native-viewer.js',r=>r.continue());
 const csp=fs.readFileSync(path.resolve(__dirname,'../../src/Frontend/StudioHeaders.cs'),'utf8').match(/const string Csp = "([^"]+)"/)[1].replace('frame-src https://packages.global.cloudinferenceplatform.azure.com',"frame-src 'none'");
 await page.route(origin+'/',r=>r.fulfill({contentType:'text/html',headers:{'Content-Security-Policy':csp},body:fs.readFileSync(path.resolve(__dirname,'../../src/wwwroot/index.html'))}));
 await page.route('**/viewer-redeem',r=>r.fulfill({json:{sessionId:'pc-1',ariToken:'SYNTHETIC-BROWSER-TOKEN',computerUrl:'https://ari.fixture.invalid/computers/id?api-version=1',viewerUrl:'https://packages.global.cloudinferenceplatform.azure.com/screenshare-sdk/1.0.0',mode:'interactive',expiresAt:new Date(Date.now()+60000).toISOString(),lease:'fixture-lease',controlEpoch:0}}));
 await page.route('**/frame',r=>r.fulfill({contentType:'image/png',headers:{'X-Frame-Captured-At':new Date().toISOString()},body:framePng}));
 await page.route('https://packages.global.cloudinferenceplatform.azure.com/**',r=>r.abort());
 await page.goto(origin);await page.locator('#watch:enabled').waitFor();await page.locator('#watch').click();await page.locator('#viewer-host img').waitFor();
 assert.match(await page.locator('#view-status').textContent(),/csp_blocked/);assert.doesNotMatch(await page.locator('#activity').textContent(),/ari.fixture.invalid|SYNTHETIC-BROWSER-TOKEN/);await page.close();
});

test('snapshot fallback retains epoch-bound take, click, type, Enter and return controls',async()=>{
 const page=await browser.newPage();let session={...readySession,nativeViewerBound:false,controlReady:true,controlEpoch:0};const f=await fixture(page,{state:snapshot({session,viewerReady:true})});
 await page.route('**/native-viewer.js',r=>r.fulfill({contentType:'text/javascript',body:`export async function connect(){throw Error('fixture failure');}`}));
 await page.route('**/frame',r=>r.fulfill({contentType:'image/png',headers:{'X-Frame-Captured-At':new Date().toISOString()},body:framePng}));
 const controls=[],inputs=[];await page.route('**/control',r=>{const b=r.request().postDataJSON();controls.push(b.controlOwner);session={...session,controlOwner:b.controlOwner,controlEpoch:session.controlEpoch+1};f.setState(snapshot({session,viewerReady:true}));return r.fulfill({json:{accepted:true,session}});});
 await page.route('**/input',r=>{inputs.push(r.request().postDataJSON());assert.ok(r.request().headers()['idempotency-key']);return r.fulfill({json:{accepted:true}});});
 await page.goto(origin);await page.locator('#watch:enabled').waitFor();await page.locator('#watch').click();await page.locator('#viewer-host img').waitFor();
 assert.equal(await page.locator('#take-control').isVisible(),true);await page.locator('#take-control').click();await page.locator('#human-input').waitFor();
 await page.locator('#viewer-host img').click();await page.locator('#human-type:enabled').waitFor();await page.locator('#human-text').fill('harmless fixture');await page.locator('#human-type').click();await page.locator('#human-enter:enabled').waitFor();await page.locator('#human-enter').click();await page.locator('#return-control:enabled').waitFor();await page.locator('#return-control').click();await page.locator('#take-control:enabled').waitFor();
 assert.deepEqual(controls,['human','agent']);assert.deepEqual(inputs.map(i=>i.tool),['click','type_text','press_keys']);assert.equal(inputs.every(i=>i.sessionId==='pc-1'),true);assert.equal(session.controlEpoch,2);assert.doesNotMatch(await page.locator('#view-status').textContent(),/agent paused/);assert.equal(await page.locator('#human-input').isHidden(),true);assert.equal(f.calls.some(c=>c.path.endsWith('/checkout')||c.path.endsWith('/end')),false);await page.close();
});

test('native failure preserves a redacted reason in snapshots and Activity',async()=>{
 const page=await browser.newPage();const f=await fixture(page,{state:snapshot({session:{...readySession,nativeViewerBound:false},viewerReady:true})});
 await page.route('**/native-viewer.js',r=>r.fulfill({contentType:'text/javascript',body:`export async function connect(){const e=Error('secret https://credential.invalid/?token=secret');e.code='sdk_load_failed';throw e;}`}));
 await page.route('**/frame',r=>r.fulfill({contentType:'image/png',headers:{'X-Frame-Captured-At':new Date().toISOString()},body:framePng}));
 let event;await page.route('**/viewer-event',r=>{event=r.request().postDataJSON();return r.fulfill({json:{accepted:true}});});
 await page.goto(origin);await page.locator('#watch:enabled').waitFor();await page.locator('#watch').click();await page.locator('#viewer-host img').waitFor();
 assert.match(await page.locator('#view-status').textContent(),/sdk_load_failed/);
 assert.match(await page.locator('#activity').textContent(),/sdk_load_failed/);
 assert.equal(event.reason,'sdk_load_failed');
 assert.doesNotMatch(await page.locator('body').textContent(),/credential.invalid|token=secret/);await page.close();
});

test('native wrapper loads with SRI without depending on CDN CORS or any session',async()=>{
 const page=await browser.newPage();const externalScripts=[];page.on('request',r=>{if(r.resourceType()==='script'&&new URL(r.url()).origin!==origin)externalScripts.push(r);});await page.route('https://packages.global.cloudinferenceplatform.azure.com/**',r=>r.abort());
 await page.goto(origin);
 const result=await page.evaluate(async()=>{const a=await import('/native-viewer.js');const c=new AbortController();c.abort();let apiCalls=0;try{await a.connect({signal:c.signal,api:async()=>{apiCalls++;}});}catch{}return{loaded:typeof window.ScreenShareViewer==='function',apiCalls};});
 assert.equal(result.loaded,true,'SDK cannot load against the observed CDN without CORS');assert.equal(result.apiCalls,0);assert.equal(externalScripts.length,0);await page.close();
});

test('production native adapter loads SRI-pinned wrapper and gates iframe input on pause and acknowledgements',async()=>{
 const page=await browser.newPage();const logs=[];page.on('console',m=>logs.push(m.text()));
 let session={...readySession,controlReady:true,controlEpoch:0};const f=await fixture(page,{state:snapshot({session,viewerReady:true})});
 await page.route('**/native-viewer.js',r=>r.continue());
 const sdk=fs.readFileSync(path.resolve(__dirname,'../fixtures/screenshare-embed-1.0.0.js'));
 assert.equal(require('node:crypto').createHash('sha256').update(sdk).digest('hex'),'e1d91e02bf3fb476946b95fb5b10e567a78ff81778cfa9f28edb96b8cacc3118');
 assert.deepEqual(fs.readFileSync(path.resolve(__dirname,'../../src/wwwroot/vendor/screenshare-embed-1.0.0.js')),sdk,'committed SDK must match the audited public artifact');
 await page.route('https://packages.global.cloudinferenceplatform.azure.com/**',r=>{
  if(r.request().url().includes('screenshare-embed.js'))return r.fulfill({contentType:'text/javascript',body:sdk}); // CDN actually sends no ACAO; never fabricate CORS readiness.
  return r.fulfill({contentType:'text/html',body:`<!doctype html><div>Offline Microsoft wrapper fixture — NOT real video</div><script>
   const p=new URLSearchParams(location.search);const post=(type,state)=>parent.postMessage({source:'screenshare-viewer',version:1,instanceId:p.get('instanceId'),type,state},p.get('parentOrigin'));
   addEventListener('message',e=>{if(e.origin!==p.get('parentOrigin'))return;const t=e.data.type; if(t==='connect')post('status-changed','connected');if(t==='take-control')setTimeout(()=>post('status-changed','controlling'),100);if(t==='release-control')setTimeout(()=>post('status-changed','view-only'),100);});post('iframe-ready');</script>`});
 });
 await page.route('**/viewer-redeem',r=>r.fulfill({json:{sessionId:'pc-1',ariToken:'SYNTHETIC-BROWSER-TOKEN',computerUrl:'https://ari.fixture.invalid/computers/id?api-version=1',viewerUrl:'https://packages.global.cloudinferenceplatform.azure.com/screenshare-sdk/1.0.0',mode:'interactive',expiresAt:new Date(Date.now()+60000).toISOString(),lease:'fixture-lease',controlEpoch:0}}));
 const phases=[];let pauseStarted=0;
 await page.route('**/viewer-control',async r=>{const action=r.request().postDataJSON().action;phases.push(action);if(action==='take')pauseStarted=Date.now();session={...session,controlOwner:'human',controlEpoch:1};f.setState(snapshot({session,viewerReady:true}));await r.fulfill({status:action==='take'?202:200,json:{state:action==='take'?'pausing':'ready',transition:'fixture-transition',controlEpoch:1}});});
 await page.route('**/viewer-control-status',r=>r.fulfill({json:{state:Date.now()-pauseStarted<14000?'pausing':'ready',phase:'take',transition:'fixture-transition',controlEpoch:1}}));
 await page.route('**/viewer-ack',async r=>{const state=r.request().postDataJSON().state;phases.push(state);session={...session,controlOwner:state==='view-only'?'agent':'human',controlEpoch:state==='view-only'?2:1};f.setState(snapshot({session,viewerReady:true}));await r.fulfill({json:{accepted:true,controlEpoch:session.controlEpoch}});});
 await page.route('**/viewer-close',r=>r.fulfill({json:{closed:true}}));
 await page.goto(origin);await page.locator('#watch:enabled').waitFor();await page.locator('#watch').click();
 await page.getByText('Live video',{exact:true}).waitFor();await page.locator('#take-control:enabled').waitFor();
 assert.equal(await page.locator('#viewer-host').evaluate(e=>e.inert),true);
 await page.locator('#take-control').click();await page.waitForTimeout(11000);assert.deepEqual(phases,['take']);assert.equal(await page.locator('#viewer-host').evaluate(e=>e.inert),true);
 assert.match(await page.locator('#ownership').textContent(),/Pausing agent — waiting for the current action to finish \(1[01] s\)/);
 if(process.env.UI_SCREENSHOTS)await page.screenshot({path:path.join(process.env.UI_SCREENSHOTS,'m8-pausing.png')});
 await page.locator('#return-control:enabled').waitFor();assert.equal(await page.locator('#viewer-host').evaluate(e=>e.inert),false);
 assert.equal(await page.locator('#human-input').isVisible(),false);
 await page.locator('#return-control').click();await page.locator('#take-control:enabled').waitFor();assert.equal(await page.locator('#viewer-host').evaluate(e=>e.inert),true);
 assert.deepEqual(phases,['take','controlling','release','view-only']);
 assert.equal(await page.locator('#view-status').textContent(),'Live video');
 assert.equal(await page.locator('#ownership').textContent(),'Agent in control');
 assert.equal(await page.locator('#message').isDisabled(),false);
 if(process.env.UI_SCREENSHOTS)await page.screenshot({path:path.join(process.env.UI_SCREENSHOTS,'m9-return-ack.png')});
 await page.locator('#stop-viewing').click();assert.equal(await page.locator('#viewer-host iframe').count(),0);
 assert.equal(await page.evaluate(()=>localStorage.length+sessionStorage.length),0);assert.equal(logs.some(x=>x.includes('SYNTHETIC-BROWSER-TOKEN')),false);
 assert.equal(f.calls.filter(c=>c.path.endsWith('/checkout')||c.path.endsWith('/end')).length,0);
 await page.close();
});

test("watch-only adapter reuses pinned constructor and requires independent frame evidence", async () => {
  const page = await browser.newPage();
  await page.goto(origin);
  const result = await page.evaluate(async () => {
    const adapter = await import('/viewer-adapter.js');
    if (typeof adapter.createViewerAdapter !== 'function') return { seam: false };
    const statuses = [], calls = [], handlers = {};
    let frame;
    class LocalViewerFixture {
      constructor(options) { calls.push({ type: 'constructor', ...options, container: options.container.id }); }
      on(name, fn) { handlers[name] = fn; }
      off(name) { delete handlers[name]; }
      async connect(token) { calls.push({ type: 'connect', token }); handlers.statusChanged('connected'); }
      stop() { calls.push({ type: 'stop' }); }
      takeControl() { throw Error('Control must never be called'); }
      releaseControl() { throw Error('Control must never be called'); }
    }
    const session = {
      sessionId: 'pc-1', mode: 'viewonly',
      viewerUrl: adapter.viewerContract.viewerUrl,
      computerUrl: 'https://fixture.invalid/computers/pc-1?api-version=2026-01-01',
      ariToken: 'fixture-ari-token', expiresAt: new Date(Date.now() + 60000).toISOString(),
    };
    const local = adapter.createViewerAdapter({
      Viewer: LocalViewerFixture,
      redeem: async input => { calls.push({ type: 'redeem', ticket: input.ticket, sessionId: input.sessionId }); return session; },
      observeFrames: ({ onFrame }) => { frame = onFrame; return () => calls.push({ type: 'unobserve' }); },
    });
    const instance = await local.connect({ element: document.querySelector('#viewer-host'),
      ticket: 'fixture-ticket', sessionId: 'pc-1', signal: new AbortController().signal,
      onStatus: value => statuses.push(value),
    });
    const beforeFrame = statuses.slice();
    frame(); // Test-only observation; not Microsoft/video proof.
    const afterFrame = statuses.slice();
    instance.disconnect(); instance.disconnect(); frame();
    return { seam: true, beforeFrame, afterFrame, statuses, calls, methods: Object.keys(instance), handlers: Object.keys(handlers) };
  });
  assert.equal(result.seam, true, 'missing watch-only adapter lifecycle seam');
  assert.equal(result.beforeFrame.some(s => s.frameObserved), false);
  assert.deepEqual(result.afterFrame.at(-1), { state: 'connected', frameObserved: true });
  assert.deepEqual(result.statuses, result.afterFrame);
  assert.deepEqual(result.methods, ['disconnect']);
  assert.deepEqual(result.handlers, []);
  assert.equal(result.calls.filter(c => c.type === 'stop').length, 1);
  assert.equal(result.calls.filter(c => c.type === 'unobserve').length, 1);
  assert.deepEqual(result.calls.find(c => c.type === 'constructor'), {
    type: 'constructor', container: 'viewer-host',
    computerUrl: 'https://fixture.invalid/computers/pc-1?api-version=2026-01-01',
    viewerUrl: 'https://packages.global.cloudinferenceplatform.azure.com/screenshare-sdk/1.0.0', mode: 'viewOnly',
  });
  assert.equal(result.calls.find(c => c.type === 'connect').token, 'fixture-ari-token');
  assert.equal(await page.locator('iframe').count(), 0);
  await page.close();
});

test("adapter rejects unbound, interactive, expired or unpinned redemption before construction", async () => {
  const page = await browser.newPage();
  await page.goto(origin);
  const results = await page.evaluate(async () => {
    const a = await import('/viewer-adapter.js');
    const base = { sessionId: 'pc-1', mode: 'viewonly', viewerUrl: a.viewerContract.viewerUrl,
      computerUrl: 'https://fixture.invalid/computers/pc-1?api-version=2026-01-01', ariToken: 'secret-fixture',
      expiresAt: new Date(Date.now() + 60000).toISOString() };
    const cases = [ { sessionId: 'other' }, { mode: 'interactive' }, { expiresAt: '2000-01-01' },
      { viewerUrl: 'https://untrusted.invalid/sdk' }, { ariToken: '' }, { computerUrl: 'https://fixture.invalid/no-api-version' },
      { computerUrl: 'http://fixture.invalid/?api-version=v1' }, { computerUrl: 'https://secret:secret@fixture.invalid/?api-version=v1' } ];
    const results = [];
    for (const invalid of cases) {
      let constructed = 0;
      const local = a.createViewerAdapter({
        Viewer: class { constructor() { constructed++; } on() {} off() {} async connect() {} stop() {} },
        redeem: async () => ({ ...base, ...invalid }), observeFrames: () => () => {},
      });
      let message = null;
      try { (await local.connect({ element: document.querySelector('#viewer-host'), ticket: 'secret-ticket', sessionId: 'pc-1',
        signal: new AbortController().signal, onStatus() {} })).disconnect(); } catch (error) { message = error.message; }
      results.push({ constructed, message });
    }
    return results;
  });
  for (const result of results) {
    assert.equal(result.constructed, 0, 'unsafe redemption must never construct a viewer');
    assert.equal(result.message, 'Viewer credentials could not be verified.');
  }
  await page.close();
});

for (const scenario of ['abort-before', 'abort-redeem', 'abort-connect', 'connect-error', 'sdk-expired', 'sdk-disconnected', 'sdk-controlling']) {
  test(`adapter lifecycle cleans up and suppresses late evidence: ${scenario}`, async () => {
    const page = await browser.newPage();
    await page.goto(origin);
    const result = await page.evaluate(async scenario => {
      const a = await import('/viewer-adapter.js');
      const controller = new AbortController(), statuses = [], handlers = {};
      let constructed = 0, stopped = 0, unobserved = 0, redeemed = 0, frame, finishRedeem;
      const session = { sessionId: 'pc-1', mode: 'viewonly', viewerUrl: a.viewerContract.viewerUrl,
        computerUrl: 'https://fixture.invalid/computers/pc-1?api-version=v1', ariToken: 'secret-fixture',
        expiresAt: new Date(Date.now() + 60000).toISOString() };
      const local = a.createViewerAdapter({
        Viewer: class {
          constructor() { constructed++; document.querySelector('#viewer-host').append(document.createElement('span')); }
          on(name, fn) { handlers[name] = fn; }
          off(name) { delete handlers[name]; }
          connect() {
            if (scenario === 'connect-error') throw Error('secret-fixture secret-ticket');
            if (scenario === 'abort-connect') return new Promise(() => {});
            return Promise.resolve();
          }
          stop() { stopped++; }
        },
        redeem: async () => { redeemed++; return scenario === 'abort-redeem'
          ? new Promise(resolve => { finishRedeem = () => resolve(session); }) : session; },
        observeFrames: ({ onFrame }) => { frame = onFrame; return () => unobserved++; },
      });
      if (scenario === 'abort-before') controller.abort(new Error('secret-ticket'));
      let outcome;
      const pending = local.connect({ element: document.querySelector('#viewer-host'), ticket: 'secret-ticket', sessionId: 'pc-1',
        signal: controller.signal, onStatus: s => statuses.push(s) })
        .then(instance => { outcome = 'resolved'; return instance; }, error => { outcome = error.name === 'AbortError' ? 'aborted' : error.message; });
      await new Promise(resolve => setTimeout(resolve, 20));
      if (scenario.startsWith('abort-')) controller.abort();
      else if (scenario.startsWith('sdk-')) {
        if (scenario === 'sdk-expired') handlers.error('TOKEN_EXPIRED', 'secret-fixture');
        else handlers.statusChanged(scenario === 'sdk-controlling' ? 'controlling' : 'disconnected');
      }
      // A hung connect must settle on abort without waiting on SDK/redeem promises.
      await Promise.race([pending, new Promise(resolve => setTimeout(resolve, 100))]);
      finishRedeem?.(); frame?.();
      await new Promise(resolve => setTimeout(resolve, 10));
      return { outcome: outcome || 'hung', constructed, stopped, unobserved, redeemed, statuses,
        remaining: document.querySelector('#viewer-host').childElementCount, handlers: Object.keys(handlers),
        storage: localStorage.length + sessionStorage.length };
    }, scenario);
    if (scenario.startsWith('abort-')) assert.equal(result.outcome, 'aborted');
    else if (scenario === 'connect-error') assert.equal(result.outcome, 'Viewer connection failed.');
    else assert.equal(result.statuses.at(-1).state, scenario === 'sdk-expired' ? 'expired' : scenario === 'sdk-disconnected' ? 'disconnected' : 'error');
    assert.equal(result.statuses.some(s => s.frameObserved), false);
    assert.equal(result.constructed, ['abort-before', 'abort-redeem'].includes(scenario) ? 0 : 1);
    assert.equal(result.stopped, result.constructed);
    assert.equal(result.unobserved, result.constructed);
    assert.equal(result.remaining, 0);
    assert.equal(result.storage, 0);
    assert.deepEqual(result.handlers, []);
    if (scenario === 'abort-before') assert.equal(result.redeemed, 0);
    assert.equal(await page.locator('iframe').count(), 0);
    await page.close();
  });
}

test("adapter forgets prior frames on reconnect and closes at credential expiry", async () => {
  const page = await browser.newPage();
  await page.goto(origin);
  const result = await page.evaluate(async () => {
    const a = await import('/viewer-adapter.js');
    const statuses = [], handlers = {};
    let frame, stopped = 0;
    const local = a.createViewerAdapter({
      Viewer: class { on(name, fn) { handlers[name] = fn; } off(name) { delete handlers[name]; }
        async connect() { handlers.statusChanged('connected'); } stop() { stopped++; } },
      redeem: async () => ({ sessionId: 'pc-1', mode: 'viewonly', viewerUrl: a.viewerContract.viewerUrl,
        computerUrl: 'https://fixture.invalid/?api-version=v1', ariToken: 'fixture-token',
        expiresAt: new Date(Date.now() + 150).toISOString() }),
      observeFrames: ({ onFrame }) => { frame = onFrame; return () => {}; },
    });
    await local.connect({ element: document.querySelector('#viewer-host'), ticket: 'fixture-ticket', sessionId: 'pc-1',
      signal: new AbortController().signal, onStatus: s => statuses.push(s) });
    frame(); handlers.statusChanged('connecting'); handlers.statusChanged('connected');
    const reconnected = statuses.at(-1);
    await new Promise(resolve => setTimeout(resolve, 220)); frame();
    return { reconnected, statuses, stopped };
  });
  assert.deepEqual(result.reconnected, { state: 'connected', frameObserved: false });
  assert.deepEqual(result.statuses.at(-1), { state: 'expired', frameObserved: false });
  assert.equal(result.stopped, 1);
  await page.close();
});

test("native reconnect hides stale stage and labels SDK connection without claiming frame proof", async () => {
  const page = await browser.newPage();
  await fixture(page, { state: snapshot({ session: readySession, viewerReady: true }) });
  await page.route('**/native-viewer.js', r => r.fulfill({ contentType: 'text/javascript', body: `
    export async function connect({element,onStatus}) {
      window.localFixtureStatus = onStatus;
      element.textContent = 'Local fixture, not a Cloud PC';
      onStatus({state:'connected',frameObserved:true});
      return {disconnect(){element.replaceChildren();}};
    }` }));
  await page.goto(origin);
  await page.locator('#watch:enabled').waitFor();
  await page.locator('#watch').click();
  await page.getByText('Live video', { exact: true }).waitFor();
  await page.evaluate(() => window.localFixtureStatus({ state: 'connecting', frameObserved: false }));
  assert.equal(await page.locator('#view-status').textContent(), 'Connecting · not live');
  assert.equal(await page.locator('#viewer-host').isHidden(), true);
  await page.evaluate(() => window.localFixtureStatus({ state: 'connected', frameObserved: false }));
  assert.equal(await page.locator('#view-status').textContent(), 'Live video');
  await page.evaluate(() => window.localFixtureStatus({ state: 'connected', frameObserved: true }));
  await page.getByText('Live video', { exact: true }).waitFor();
  assert.equal(await page.locator('#viewer-host').isVisible(), true);
  await page.close();
});

const readySession = {
  id: "pc-1",
  status: "ready",
  viewerKind: "native",
  controlOwner: "agent",
  canEnd: true,
  canWatch: true,
};
test("STOP requires confirmation and remains Ending until authoritative readback; cancelling does not post", async () => {
  const page = await browser.newPage();
  const f = await fixture(page, { state: snapshot({ session: readySession }) });
  await page.goto(origin);
  await page.locator("#stop:enabled").waitFor();
  await page.locator("#stop").click();
  await page.getByRole("button", { name: "Keep session", exact: true }).click();
  assert.equal(f.calls.filter((c) => c.path.endsWith("/end")).length, 0);
  await page.locator("#stop").click();
  await page
    .getByRole("button", { name: "End Cloud PC session", exact: true })
    .click();
  await page
    .getByText("Ending · awaiting confirmation", { exact: true })
    .waitFor();
  assert.equal(f.calls.filter((c) => c.path.endsWith("/end")).length, 1);
  assert.equal(
    await page.locator("#session-status").textContent(),
    "Ending · awaiting confirmation",
  );
  assert.equal(await page.locator("#send").isDisabled(), true);
  await page.close();
});
test("watch needs real adapter status; Stop viewing never ends the Cloud PC and next watch gets a fresh ticket", async () => {
  const page = await browser.newPage();
  const f = await fixture(page, {
    state: snapshot({ session: readySession, viewerReady: true }),
  });
  await page.goto(origin);
  await page.locator("#watch:enabled").waitFor();
  await page.locator("#watch").click();
  await page.getByText("Live video", { exact: true }).waitFor();
  await page.locator("#stop-viewing").click();
  assert.equal(f.calls.filter((c) => c.path.endsWith("/end")).length, 0);
  assert.equal(await page.locator("#viewer-host").isHidden(), true);
  await page.locator("#watch").click();
  await page.getByText("Live video", { exact: true }).waitFor();
  assert.equal(
    f.calls.filter((c) => c.path.endsWith("/viewer-ticket")).length,
    2,
  );
  await page.evaluate(() => dispatchEvent(new PageTransitionEvent("pagehide")));
  assert.equal(await page.locator("#viewer-host").isHidden(), true);
  assert.equal(await page.locator("#send").isDisabled(), true);
  assert.equal(await page.evaluate(() => localStorage.length), 0);
  await page.close();
});
test("ambiguous send is never automatically replayed by reconnect", async () => {
  const page = await browser.newPage();
  const f = await fixture(page, { onTurn: (r) => r.abort("failed") });
  await page.goto(origin);
  await page.locator("#message:enabled").waitFor();
  await page.locator("#message").fill("START DEMO");
  await page.locator("#send").click();
  await page.getByText("Delivery unknown", { exact: true }).waitFor();
  await page.locator("#refresh").click();
  await page.locator('#connection-title').filter({hasText:'Workspace connected'}).waitFor({state:'attached'});
  assert.equal(await page.locator("#send").isDisabled(), true);
  assert.equal(f.calls.filter((c) => c.path.endsWith("/turns")).length, 1);
  const key = f.calls.find((c) => c.path.endsWith("/turns")).body
    .clientRequestId;
  f.setState(
    snapshot({
      sequence: 2,
      submissions: [{ clientRequestId: key, status: "rejected" }],
    }),
  );
  await page.locator("#refresh").click();
  await page.locator("#message:enabled").waitFor();
  assert.equal(await page.locator("#message").inputValue(), "START DEMO");
  await page.close();
});
test("SSE renders plain text from the server and ignores old sequence or ended-session reopening", async () => {
  const page = await browser.newPage();
  const next = snapshot({
    sequence: 2,
    messages: [
      {
        id: "m1",
        role: "assistant",
        text: "<img src=x onerror=alert(1)> Server reply",
      },
    ],
  });
  await fixture(page, {
    event: {
      conversationId: "conv-1",
      sequence: 2,
      sessionId: null,
      snapshot: next,
    },
  });
  await page.goto(origin);
  await page
    .getByText("<img src=x onerror=alert(1)> Server reply", { exact: true })
    .waitFor();
  assert.equal(await page.locator("#messages img").count(), 0);
  await page.close();
  const second = await browser.newPage();
  await fixture(second, {
    state: snapshot({
      sequence: 5,
      session: { ...readySession, status: "ended" },
    }),
    event: {
      conversationId: "conv-1",
      sequence: 6,
      sessionId: "pc-1",
      snapshot: snapshot({ sequence: 6, session: readySession }),
    },
  });
  await second.goto(origin);
  // The fixture's event stream closes at once, so the status line soon reads "Connection interrupted".
  // The stage title keeps the session's own state, and would change if the ended session were reopened.
  await second.getByText("Cloud PC session ended", { exact: true }).waitFor();
  await second.waitForTimeout(150);
  assert.equal(await second.locator("#stage-title").textContent(), "Cloud PC session ended");
  assert.equal(await second.locator("#stop").isDisabled(), true);
  await second.close();
});

test("401 shows sign in and never opens a conversation; unauthorized 200 stays locked", async () => {
  const page = await browser.newPage();
  await page.route("**/ui/me", (r) => r.fulfill({ status: 401, json: {} }));
  await page.goto(origin);
  await page.getByRole("link", { name: "Sign in with Microsoft" }).waitFor();
  assert.equal(await page.locator("#message").isDisabled(), true);
  await page.unroute("**/ui/me");
  await page.route("**/ui/me", (r) =>
    r.fulfill({ json: { authorized: false, chatReady: true } }),
  );
  await page.getByRole("button", { name: "Reconnect", exact: true }).click();
  await page
    .locator('#connection-title').filter({hasText:'Browser connection unavailable'}).waitFor({state:'attached'});
  assert.equal(await page.locator("#message").isDisabled(), true);
  await page.close();
});
test("current host identity-only response shows presenter but cannot enable browser transport", async () => {
  const page = await browser.newPage();
  const f = await fixture(page, {
    me: {
      authenticated: true,
      presenter: "Host presenter",
      capabilities: { chat: false, stream: false },
    },
  });
  await page.goto(origin);
  await page
    .locator('#connection-title').filter({hasText:'Browser transport not configured'}).waitFor({state:'attached'});
  assert.equal(
    await page.locator("#presenter").textContent(),
    "Host presenter",
  );
  assert.equal(await page.locator("#message").isDisabled(), true);
  assert.equal(f.calls.length, 1);
  await page.close();
});
test("an existing session remains cancellable when chat transport is unavailable", async () => {
  const page = await browser.newPage();
  await fixture(page, {
    me: {
      authorized: true,
      displayName: "Local presenter",
      csrfToken: "test-csrf",
      chatReady: false,
      conversationId: "conv-1",
    },
    state: snapshot({
      transportReady: false,
      canSend: false,
      session: readySession,
    }),
  });
  await page.goto(origin);
  await page
    .locator('#connection-title').filter({hasText:'Browser transport not configured'}).waitFor({state:'attached'});
  assert.equal(await page.locator("#stop").isEnabled(), true);
  assert.equal(await page.locator("#message").isDisabled(), true);
  await page.close();
});
test("a malformed snapshot cannot claim there is no Cloud PC session", async () => {
  const page = await browser.newPage();
  await fixture(page, { state: snapshot({ session: undefined }) });
  await page.goto(origin);
  await page
    .locator('#connection-title').filter({hasText:'Browser connection unavailable'}).waitFor({state:'attached'});
  assert.equal(
    await page.locator("#session-status").textContent(),
    "Browser connection unavailable",
  );
  assert.equal(await page.locator("#message").isDisabled(), true);
  await page.close();
});
test("server send denial is respected even when the transport is ready", async () => {
  const page = await browser.newPage();
  await fixture(page, { state: snapshot({ canSend: false }) });
  await page.goto(origin);
  await page.locator('#connection-title').filter({hasText:'Workspace connected'}).waitFor({state:'attached'});
  assert.equal(await page.locator("#send").isDisabled(), true);
  await page.close();
});
test("viewer never labels a connection without an observed frame as Live; missing SDK fails honestly", async () => {
  const page = await browser.newPage();
  await fixture(page, {
    state: snapshot({ session: readySession, viewerReady: true }),
    noFrame: true,
  });
  await page.goto(origin);
  await page.locator("#watch:enabled").waitFor();
  await page.locator("#watch").click();
  await page.getByText("Connecting · not live", { exact: true }).waitFor();
  assert.equal(
    await page.getByText("Live video", { exact: true }).count(),
    0,
  );
  await page.locator("#stop-viewing").click();
  await page.close();
  const other = await browser.newPage();
  await fixture(other, {
    state: snapshot({ session: readySession, viewerReady: true }),
    adapterMissing: true,
  });
  await other.goto(origin);
  await other.locator("#watch:enabled").waitFor();
  await other.locator("#watch").click();
  await other.getByRole("alert").waitFor();
  assert.equal(await other.locator("#watch").isEnabled(), true);
  assert.equal(
    await other.getByText("Live video", { exact: true }).count(),
    0,
  );
  await other.close();
});
test("expired tickets fail closed without displaying a frame", async () => {
  const page = await browser.newPage();
  await fixture(page, {
    state: snapshot({ session: readySession, viewerReady: true }),
    ticket: {
      ticket: "expired",
      sessionId: "pc-1",
      expiresAt: "2000-01-01T00:00:00Z",
    },
  });
  await page.goto(origin);
  await page.locator("#watch:enabled").waitFor();
  await page.locator("#watch").click();
  await page.getByRole("alert").waitFor();
  assert.equal(await page.locator("#viewer-host").isHidden(), true);
  await page.close();
});
test("an ended old session cannot replace a newer session even with a later event sequence", async () => {
  const page = await browser.newPage();
  const newState = snapshot({
    sequence: 6,
    session: { ...readySession, id: "pc-2" },
    messages: [{ id: "new", role: "service", text: "New session state" }],
  });
  const oldState = snapshot({
    sequence: 7,
    session: readySession,
    messages: [
      { id: "old", role: "service", text: "Incorrect reopened old session" },
    ],
  });
  await fixture(page, {
    state: snapshot({
      sequence: 5,
      session: { ...readySession, status: "ended" },
    }),
    events: [
      {
        conversationId: "conv-1",
        sequence: 6,
        sessionId: "pc-2",
        snapshot: newState,
      },
      {
        conversationId: "conv-1",
        sequence: 7,
        sessionId: "pc-1",
        snapshot: oldState,
      },
    ],
  });
  await page.goto(origin);
  await page.getByText("New session state", { exact: true }).waitFor();
  assert.equal(
    await page
      .getByText("Incorrect reopened old session", { exact: true })
      .count(),
    0,
  );
  await page.close();
});
test("SSE interruption reads state before reconnecting and never replays task writes", async () => {
  const page = await browser.newPage();
  const old = snapshot({
    sequence: 1,
    messages: [
      {
        id: "old",
        role: "assistant",
        text: "Stale text must not replace the newer snapshot",
      },
    ],
  });
  const f = await fixture(page, {
    state: snapshot({ sequence: 3 }),
    event: {
      conversationId: "conv-1",
      sequence: 1,
      sessionId: null,
      snapshot: old,
    },
  });
  await page.goto(origin);
  await page.locator('#session-status').filter({hasText:'Connection interrupted'})
    .waitFor();
  assert.equal(await page.locator("#send").isDisabled(), true);
  await page.waitForTimeout(1800);
  assert.ok(
    f.calls.filter(
      (c) => c.method === "GET" && c.path === "/ui/conversations/conv-1",
    ).length >= 2,
  );
  assert.equal(f.calls.filter((c) => c.method === "POST").length, 0);
  assert.equal(
    await page
      .getByText("Stale text must not replace the newer snapshot", {
        exact: true,
      })
      .count(),
    0,
  );
  await page.close();
});
test("human control blocks composer and browser console is clean at desktop and mobile sizes", async () => {
  for (const width of [1440, 390]) {
    const page = await browser.newPage({ viewport: { width, height: 900 } });
    const errors = [];
    page.on("pageerror", (e) => errors.push(e.message));
    await fixture(page, {
      state: snapshot({ session: { ...readySession, controlOwner: "human" } }),
    });
    await page.goto(origin);
    await page.locator('#connection-title').filter({hasText:'Workspace connected'}).waitFor({state:'attached'});
    assert.equal(await page.locator("#send").isDisabled(), true);
    assert.equal(
      await page.evaluate(
        () => document.documentElement.scrollWidth <= innerWidth,
      ),
      true,
    );
    if (width === 390) {
      await page.getByRole("tab", { name: "Chat", exact: true }).focus();
      await page.keyboard.press("ArrowRight");
      assert.equal(
        await page
          .getByRole("tab", { name: "Live view", exact: true })
          .getAttribute("aria-selected"),
        "true",
      );
    }
    assert.deepEqual(errors, []);
    if (process.env.UI_SCREENSHOTS) {
      fs.mkdirSync(path.join(__dirname, "artifacts"), { recursive: true });
      await page.screenshot({
        path: path.join(__dirname, `artifacts/studio-${width}.png`),
        fullPage: true,
      });
    }
    await page.close();
  }
});
test("authorized chat sends one CSRF-protected idempotent request; Shift+Enter is a newline", async () => {
  const page = await browser.newPage();
  const { calls } = await fixture(page);
  await page.goto(origin);
  await page.locator("#message:enabled").waitFor();
  await page.locator("#message").fill("Hello");
  await page.locator("#message").press("Shift+Enter");
  assert.equal(await page.locator("#message").inputValue(), "Hello\n");
  await page.locator("#message").press("Enter");
  await page.waitForTimeout(200);
  await page.locator("#composer").evaluate((el) => el.requestSubmit());
  const turns = calls.filter((c) => c.path.endsWith("/turns"));
  assert.equal(turns.length, 1);
  assert.equal(turns[0].body.text, "Hello");
  assert.equal(turns[0].headers["x-csrf-token"], "test-csrf");
  assert.equal(
    turns[0].headers["idempotency-key"],
    turns[0].body.clientRequestId,
  );
  assert.equal(await page.locator("#send").isDisabled(), true);
  await page
    .getByText("Accepted · waiting for agent", { exact: true })
    .waitFor();
  await page.close();
});

// ---------------------------------------------------------------------------------------------------------
// Fluent workspace pages (Recordings, Saved prompts, Activity, Presenters, Settings). All data is fixture data.
const OWNER = '22222222-2222-2222-2222-222222222222', MEGAN = '44444444-4444-4444-4444-444444444444';
const fixtureRecordings = [
  {id:'aaaaaaaa-0000-4000-8000-000000000001',startedAt:'2026-12-27T14:05:00Z',durationSeconds:1322,sizeBytes:213800000,on:false,ended:true,mp4Ready:true,assembling:false,frameCount:661},
  {id:'aaaaaaaa-0000-4000-8000-000000000002',startedAt:'2026-12-26T11:20:00Z',durationSeconds:488,sizeBytes:77600000,on:false,ended:true,mp4Ready:false,assembling:true,frameCount:244},
  {id:'aaaaaaaa-0000-4000-8000-000000000003',startedAt:'2026-12-28T10:02:00Z',durationSeconds:252,sizeBytes:40200000,on:true,ended:false,mp4Ready:false,assembling:false,frameCount:126},
];
function presenterRoutes(page, {canManage=true, searchError=null}={}) {
  const writes=[];
  let list=[{oid:OWNER,displayName:'Adam Nichols',email:'adam@contoso.example',owner:true,addedAt:null,me:true},
            {oid:'33333333-3333-3333-3333-333333333333',displayName:'Alex Wilber',email:'alexw@contoso.example',owner:false,addedAt:'2026-12-27T12:00:00Z',me:false}];
  return page.route('**/ui/presenters**', async r => {
    const req=r.request(), url=new URL(req.url());
    if(req.method()!=='GET') writes.push({method:req.method(),path:url.pathname,body:req.postDataJSON(),csrf:req.headers()['x-csrf-token']});
    if(url.pathname==='/ui/presenters/search') return searchError ? r.fulfill({status:503,json:{error:searchError}})
      : r.fulfill({json:{people:[{oid:MEGAN,displayName:'Megan Bowen',email:'meganb@contoso.example',alreadyPresenter:false},{oid:OWNER,displayName:'Adam Nichols',email:'adam@contoso.example',alreadyPresenter:true}]}});
    if(req.method()==='POST'){ list=[...list,{oid:MEGAN,displayName:'Megan Bowen',email:'meganb@contoso.example',owner:false,addedAt:new Date().toISOString(),me:false}]; return r.fulfill({status:201,json:list.at(-1)}); }
    if(req.method()==='DELETE'){ list=list.filter(p=>!url.pathname.endsWith(p.oid)); return r.fulfill({status:204}); }
    return r.fulfill({json:{canManage,presenters:list}});
  }).then(()=>writes);
}
test('Fluent shell: nav marks the current page and pages read data only when shown', async () => {
  const page=await browser.newPage({viewport:{width:1440,height:900}});
  const f=await fixture(page);await presenterRoutes(page);
  await page.route('**/ui/connections',r=>r.fulfill({json:{install:{agent:'Studio agent',model:'gpt-6-luna',modelHost:'contoso.openai.azure.com',poolConfigured:true},lastCheck:null,checkedAt:null}}));
  await page.goto(origin);await page.locator('#message:enabled').waitFor();
  assert.equal(await page.locator('[data-nav=session]').getAttribute('aria-current'),'page');
  for (const p of ['/ui/presenters','/ui/connections','/ui/recordings','/ui/activity']) assert.equal(f.calls.filter(c=>c.path===p).length,0,p);
  await page.getByRole('link',{name:'Presenters'}).click();
  await page.getByRole('heading',{name:'Presenters',exact:true}).waitFor();
  assert.equal(await page.locator('[data-nav=presenters]').getAttribute('aria-current'),'page');
  assert.equal(await page.locator('#page-session').isHidden(),true);
  await page.getByRole('link',{name:'Settings'}).click();
  await page.getByText('gpt-6-luna',{exact:false}).waitFor();
  assert.equal(await page.locator('#presenters').textContent().then(t=>t.includes('Alex Wilber')),true);
  assert.equal(f.calls.filter(c=>c.method!=='GET').length,0);
  await page.close();
});
for (const width of [1440,390]) test(`Recordings page sorts, filters, selects, plays and deletes with confirmation at ${width}px`, async () => {
  const page=await browser.newPage({viewport:{width,height:900}});
  await fixture(page);const deletes=[];
  await page.route('**/ui/recordings**', r => {
    const req=r.request(),p=new URL(req.url()).pathname;
    if(req.method()==='DELETE'){deletes.push(p);return r.fulfill({status:204});}
    if(p.endsWith('/mp4')) return r.fulfill({contentType:'video/mp4',body:Buffer.from('not-really-mp4')});
    if(p.endsWith('/timeline')) return r.fulfill({contentType:'application/json',body:JSON.stringify({startedAt:fixtureRecordings[0].startedAt,events:[{at:'2026-12-27T14:05:00Z',kind:'recording_on',caption:'Recording started'},{at:'2026-12-27T14:09:05Z',kind:'ControlTaken',caption:'Human control'}]})});
    return r.fulfill({json:{recordings:fixtureRecordings,retentionDays:7}});
  });
  await page.goto(origin+'#recordings');
  await page.locator('#recordings tr').nth(2).waitFor();
  assert.equal(await page.locator('#recordings tr').count(),3);
  assert.match(await page.locator('#recordings tr').first().textContent(),/Recording now/); // newest first
  await page.locator('#recordings-filter').selectOption('ready');
  assert.equal(await page.locator('#recordings tr').count(),1);
  await page.locator('#recordings-filter').selectOption('');
  if (width===1440) { await page.locator('th button[data-sort=durationSeconds]').click(); assert.match(await page.locator('#recordings tr').first().textContent(),/4:12/); }
  else { await page.locator('th button[data-sort=startedAt]').click(); assert.match(await page.locator('#recordings tr').first().textContent(),/8:08/); } // Length column is hidden on phones
  assert.equal(await page.locator('#recordings tr').first().getByRole('button',{name:'Delete'}).isVisible(),true);
  assert.equal(await page.locator('#recordings-delete').isDisabled(),true);
  await page.locator('#recordings input[type=checkbox]:not([disabled])').first().check();
  await page.locator('#recordings-delete').filter({hasText:'Delete 1 selected'}).waitFor();
  await page.locator('#recordings-delete').click();
  await page.locator('#confirm-dialog[open]').waitFor();
  await page.locator('#confirm-cancel').click();
  assert.equal(deletes.length,0);
  await page.locator('#recordings-delete').click();await page.locator('#confirm-ok').click();
  await page.waitForTimeout(150);
  assert.equal(deletes.length,1);
  await page.locator('#recordings button[aria-label=Play]:not([disabled])').first().click();
  await page.locator('#recording-dialog[open] video').waitFor({state:'attached'});
  await page.getByText('You took control; the agent paused',{exact:true}).waitFor();
  assert.match(await page.locator('#recording-events').textContent(),/4:05/);
  await page.locator('#close-recording').click();
  assert.equal(await page.locator('video').count(),0);
  assert.equal(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),true);
  await page.close();
});
test('Saved prompts page adds, edits, reorders and deletes through the saved profile', async () => {
  const page=await browser.newPage({viewport:{width:1440,height:900}});
  const f=await fixture(page);
  let profile={theme:'system',autoStart:false,idleMinutes:15,version:0,prompts:[{id:'one',title:'One',text:'First'},{id:'two',title:'Two',text:'Second'},{id:'three',title:'Three',text:'Third'},{id:'four',title:'Four',text:'Fourth'}]};
  await page.route('**/ui/profile',r=>{if(r.request().method()==='PUT')profile={...r.request().postDataJSON(),version:profile.version+1};return r.fulfill({json:profile});});
  await page.goto(origin);await page.locator('#message:enabled').waitFor();
  assert.equal(await page.locator('#prompt-chips button').count(),3); // first three as chips, the rest via "/" or All prompts
  await page.getByRole('link',{name:'All prompts'}).click();
  await page.getByRole('heading',{name:'Saved prompts',exact:true}).waitFor();
  assert.equal(await page.locator('#prompt-list tr').count(),4);
  await page.getByRole('button',{name:'New prompt'}).click();
  await page.locator('#prompt-title').fill('Five');await page.locator('#prompt-text').fill('Fifth');
  assert.equal(await page.locator('#prompt-title-count').textContent(),'4 / 80');
  await page.getByRole('button',{name:'Save prompt'}).click();
  await page.locator('#prompt-list tr').nth(4).waitFor();
  assert.equal(profile.prompts.at(-1).title,'Five');
  await page.getByRole('button',{name:'Edit Two'}).click();
  await page.locator('#prompt-title').fill('Two edited');await page.getByRole('button',{name:'Save prompt'}).click();
  await page.waitForFunction(()=>document.querySelector('#prompt-list').textContent.includes('Two edited'));
  await page.getByRole('button',{name:'Move One down'}).click();
  await page.waitForFunction(()=>document.querySelector('#prompt-list tr b')?.textContent==='Two edited');
  assert.deepEqual(profile.prompts.slice(0,2).map(p=>p.id),['two','one']);
  await page.locator('#prompts-sort').selectOption('az');
  assert.equal(await page.getByRole('button',{name:'Move Five up'}).isDisabled(),true); // reorder only in chip order
  await page.getByRole('button',{name:'Delete Four'}).click();await page.locator('#confirm-ok').click();
  await page.waitForFunction(()=>!document.querySelector('#prompt-list').textContent.includes('Four'));
  assert.equal(profile.prompts.length,4);
  assert.ok(f.calls.filter(c=>c.method==='PUT').every(c=>c.headers['x-csrf-token']==='test-csrf'));
  await page.close();
});
test('Activity tiles, filters and search narrow the list; the nav badge clears when opened', async () => {
  const page=await browser.newPage({viewport:{width:1440,height:900}});
  const entries=[
    {sequence:1,occurredAt:'2026-12-28T17:02:01Z',source:'server',kind:'SessionRequested',level:'info',text:'Session requested'},
    {sequence:2,occurredAt:'2026-12-28T17:03:10Z',source:'server',kind:'DesktopToolDone',level:'info',text:'Cloud PC desktop tool completed'},
    {sequence:3,occurredAt:'2026-12-28T17:03:44Z',source:'server',kind:'ControlTaken',level:'info',text:'Human control acknowledged · agent paused'},
    {sequence:4,occurredAt:'2026-12-28T17:05:12Z',source:'server',kind:'DesktopToolFailed',level:'error',text:'Cloud PC tool failed · turn may continue without claiming success',category:'desktop_unknown'},
  ];
  await fixture(page,{state:snapshot({activity:entries})});
  await page.goto(origin);
  await page.locator('#nav-activity-badge').filter({hasText:'1'}).waitFor({state:'attached'});
  await openPage(page,'activity');
  await page.locator('#activity li').nth(3).waitFor();
  assert.equal(await page.locator('#nav-activity-badge').isHidden(),true);
  assert.equal(await page.locator('#tile-error').textContent(),'1');
  assert.match(await page.locator('#activity li').first().textContent(),/didn't finish/); // newest first
  await page.locator('.tile[data-tile=error]').click();
  assert.equal(await page.locator('#activity li').count(),1);
  await page.locator('.tile[data-tile=Control]').click();
  assert.equal(await page.locator('#activity li').count(),1);
  assert.match(await page.locator('#activity li').textContent(),/You took control/);
  await page.locator('.tile[data-tile=all]').click();
  await page.locator('#activity-search').fill('requested');
  assert.equal(await page.locator('#activity li').count(),1);
  await page.locator('#activity-search').fill('');await page.locator('#activity-order').selectOption('asc');
  assert.match(await page.locator('#activity li').first().textContent(),/Session requested/);
  await page.close();
});
test('Presenters: owners search and add through the server, and remove with confirmation', async () => {
  const page=await browser.newPage({viewport:{width:1440,height:900}});
  await fixture(page);const writes=await presenterRoutes(page);
  await page.goto(origin+'#presenters');
  await page.getByText('Alex Wilber',{exact:true}).waitFor();
  assert.equal(await page.locator('#presenters tr').count(),2);
  assert.equal(await page.locator('#presenters tr').first().getByRole('button',{name:'Remove'}).count(),0); // install owner
  await page.getByRole('button',{name:'Add presenters'}).click();
  await page.locator('#people-search').fill('meg');
  await page.locator('#people-results').getByText('Megan Bowen',{exact:true}).waitFor();
  assert.equal(await page.locator('#people-results input').nth(1).isDisabled(),true); // already a presenter
  await page.locator('#people-results input').first().check();
  await page.getByRole('button',{name:'Add 1 presenter'}).click();
  await page.locator('#presenter-dialog').waitFor({state:'hidden'});
  await page.locator('#presenters').getByText('Megan Bowen',{exact:true}).waitFor();
  assert.deepEqual(writes[0].body,{oid:MEGAN}); // object ID only; the server supplies the name
  assert.equal(writes[0].csrf,'test-csrf');
  await page.locator('#presenters tr',{hasText:'Alex Wilber'}).getByRole('button',{name:'Remove'}).click();
  await page.locator('#confirm-ok').click();
  await page.waitForFunction(()=>!document.querySelector('#presenters').textContent.includes('Alex Wilber'));
  assert.equal(writes.at(-1).method,'DELETE');
  await page.close();
});
test('Presenters: non-owners get a read-only list and a missing directory permission explains the fix', async () => {
  const page=await browser.newPage({viewport:{width:1440,height:900}});
  await fixture(page);await presenterRoutes(page,{canManage:false});
  await page.goto(origin+'#presenters');
  await page.getByText('Alex Wilber',{exact:true}).waitFor();
  assert.equal(await page.getByRole('button',{name:'Add presenters'}).count(),0);
  assert.equal(await page.getByRole('button',{name:'Remove'}).count(),0);
  const owner=await browser.newPage({viewport:{width:1440,height:900}});
  await fixture(owner);await presenterRoutes(owner,{searchError:'directory_permission_missing'});
  await owner.goto(origin+'#presenters');
  await owner.getByRole('button',{name:'Add presenters'}).click();
  await owner.locator('#people-search').fill('meg');
  await owner.getByText("People search isn't enabled",{exact:false}).waitFor();
  assert.equal(await owner.locator('#session-status').textContent()!=='Presenter access denied',true);
  await page.close();await owner.close();
});
test('Settings: theme cards follow the account menu, preferences save, and a connection check posts once', async () => {
  const page=await browser.newPage({viewport:{width:1440,height:900},colorScheme:'light'});
  const f=await fixture(page);let checks=0;
  await page.route('**/ui/connections',r=>r.fulfill({json:{install:{agent:'Studio agent',model:'gpt-6-luna',modelHost:'contoso.openai.azure.com',poolConfigured:true},lastCheck:null,checkedAt:null}}));
  await page.route('**/ui/connections/check',r=>{checks++;return r.fulfill({json:{install:{agent:'Studio agent',model:'gpt-6-luna',poolConfigured:true},checkedAt:new Date().toISOString(),lastCheck:{agent:{pass:true},tools:{pass:true,count:3},model:{pass:true},pool:{status:'ok',active:1,available:3}}}});});
  await page.goto(origin+'#settings');
  await page.getByText('Not checked yet.',{exact:true}).waitFor();
  await page.locator('label.theme-card',{hasText:'Dark'}).click();
  assert.equal(await page.evaluate(()=>getComputedStyle(document.documentElement).colorScheme),'dark');
  assert.equal(await page.locator('#theme').inputValue(),'dark');
  await page.locator('#idle-minutes').fill('30');await page.getByRole('button',{name:'Save settings'}).click();
  await page.getByText('Saved.',{exact:true}).waitFor();
  const put=f.calls.filter(c=>c.method==='PUT').at(-1);assert.equal(put.body.idleMinutes,30);assert.equal(put.body.theme,'dark');
  await page.getByRole('button',{name:'Check connections'}).click();
  await page.getByText('3 available',{exact:true}).waitFor();
  assert.equal(checks,1);
  await page.close();
});
test('Settings: a theme change still saving neither wipes unsaved edits nor blocks Save', async () => {
  const page=await browser.newPage();await fixture(page);
  let profile={theme:'light',autoStart:true,idleMinutes:15,prompts:[],version:0};const puts=[];let release;const stalled=new Promise(r=>release=r);
  await page.route('**/ui/profile',async r=>{
    if(r.request().method()==='PUT'){const body=r.request().postDataJSON();puts.push(body);if(puts.length===1)await stalled;profile={...body,version:profile.version+1};}
    return r.fulfill({json:profile});
  });
  await page.goto(origin+'#settings');await page.waitForFunction(()=>document.querySelector('#idle-minutes').value==='15'&&!document.querySelector('#nav-prompts-count').hidden);
  await page.locator('label.theme-card',{hasText:'Dark'}).click();
  await page.locator('#idle-minutes').fill('30');await page.locator('#auto-start').uncheck();
  await page.getByRole('button',{name:'Save settings'}).click();
  release();
  await page.getByText('Saved.',{exact:true}).waitFor({timeout:5000});
  assert.equal(puts.length,2);
  assert.deepEqual(puts[1],{theme:'dark',autoStart:false,idleMinutes:30,prompts:[],version:1});
  assert.equal(await page.locator('#idle-minutes').inputValue(),'30');
  // Edits made but not saved also survive a theme change, until Close discards them.
  await page.locator('#idle-minutes').fill('45');await page.locator('label.theme-card',{hasText:'Light'}).click();
  await page.waitForFunction(()=>document.documentElement.dataset.theme==='light');
  while(puts.length<3)await page.waitForTimeout(20);await page.waitForTimeout(100);
  assert.equal(puts[2].idleMinutes,30);
  assert.equal(await page.locator('#idle-minutes').inputValue(),'45');
  await page.locator('#close-settings').click();
  assert.equal(await page.locator('#idle-minutes').inputValue(),'30');
  await page.close();
});
// Optional visual record of every page in both themes: UI_SCREENSHOTS=<dir>
if (process.env.UI_SCREENSHOTS) for (const theme of ['light','dark']) for (const width of [1440,390]) test(`screenshots: every page in ${theme} at ${width}px`, async () => {
  const page=await browser.newPage({viewport:{width,height:width===1440?900:844},colorScheme:theme});
  const entries=[{sequence:1,occurredAt:'2026-12-28T17:02:01Z',source:'server',kind:'SessionLive',level:'info',text:'Session result: Live'},{sequence:2,occurredAt:'2026-12-28T17:03:10Z',source:'server',kind:'DesktopToolDone',level:'info',text:'Cloud PC desktop tool completed'},{sequence:3,occurredAt:'2026-12-28T17:05:12Z',source:'server',kind:'DesktopToolFailed',level:'error',text:'Cloud PC tool failed · turn may continue without claiming success',category:'desktop_unknown',nextStep:'The agent will retry or ask you.'}];
  await fixture(page,{state:snapshot({session:{...readySession,recordingId:'r',recordingOn:true},viewerReady:true,activity:entries,messages:[{id:'m1',role:'user',text:'Open q4-expenses.csv from Downloads, summarize it by category and add a chart.'},{id:'m2',role:'assistant',text:"On it. I'll work in Excel on your Cloud PC and ask before saving anything."}]})});
  await presenterRoutes(page);
  await page.route('**/ui/profile',r=>r.fulfill({json:{theme,autoStart:true,idleMinutes:15,version:0,prompts:[{id:'a',title:'Summarize the open workbook',text:'Summarize the workbook in five bullets.'},{id:'b',title:'Email the chart to finance',text:'Draft an email to finance with the chart. Do not send it.'},{id:'c',title:'Close all apps',text:'Close every app window.'},{id:'d',title:'Check Windows Update',text:'Check Windows Update and report. Do not restart.'}]}}));
  await page.route('**/ui/recordings',r=>r.fulfill({json:{recordings:fixtureRecordings,retentionDays:7}}));
  await page.route('**/ui/connections',r=>r.fulfill({json:{install:{agent:'Mauvtek Studio Agent',model:'gpt-6-luna',modelHost:'contoso.openai.azure.com',poolConfigured:true},checkedAt:new Date().toISOString(),lastCheck:{agent:{pass:true},tools:{pass:true,count:3},model:{pass:true},pool:{status:'ok',active:1,available:3}}}}));
  await page.goto(origin);await page.locator('#message:enabled').waitFor();
  const dir=process.env.UI_SCREENSHOTS;fs.mkdirSync(dir,{recursive:true});
  for (const name of ['session','recordings','prompts','activity','presenters','settings']) {
    await openPage(page,name);await page.waitForTimeout(400);
    await page.screenshot({path:path.join(dir,`page-${name}-${theme}-${width}.png`)});
  }
  if (width===1440) {
    await openPage(page,'prompts');await page.getByRole('button',{name:'Edit Email the chart to finance'}).click();await page.waitForTimeout(200);
    await page.screenshot({path:path.join(dir,`dialog-prompt-${theme}.png`)});await page.locator('#close-prompts').click();
    await openPage(page,'presenters');await page.getByRole('button',{name:'Add presenters'}).click();await page.locator('#people-search').fill('meg');
    await page.locator('#people-results').getByText('Megan Bowen').waitFor();await page.locator('#people-results input').first().check();
    await page.screenshot({path:path.join(dir,`dialog-presenters-${theme}.png`)});await page.locator('#cancel-presenters').click();
    await page.route('**/ui/recordings/**',r=>{const p=new URL(r.request().url()).pathname;return p.endsWith('/timeline')?r.fulfill({contentType:'application/json',body:JSON.stringify({startedAt:'2026-12-27T14:05:00Z',events:[{at:'2026-12-27T14:05:00Z',kind:'recording_on',caption:'Recording started'},{at:'2026-12-27T14:06:12Z',kind:'DesktopToolDone',caption:'Desktop action'},{at:'2026-12-27T14:09:05Z',kind:'ControlTaken',caption:'Human control'},{at:'2026-12-27T14:11:40Z',kind:'ControlReturned',caption:'Agent control'},{at:'2026-12-27T14:27:02Z',kind:'recording_end',caption:'Session recording ended'}]})}):r.fulfill({status:409,json:{error:'recording_not_ready'}});});
    await openPage(page,'recordings');await page.locator('#recordings button[aria-label=Play]:not([disabled])').first().click();
    await page.getByText('You took control; the agent paused').waitFor();
    await page.screenshot({path:path.join(dir,`dialog-recording-${theme}.png`)});
  }
  await page.close();
});
