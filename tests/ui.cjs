const { chromium } = require('../build/tools/ui/node_modules/playwright');
const fs = require('fs');
const path = require('path');
(async () => {
  const candidates=[process.env.AXPERF_BROWSER,'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe','C:/Program Files/Google/Chrome/Application/chrome.exe'];
  const executablePath=candidates.find(p=>p&&fs.existsSync(p));
  if(!executablePath) throw new Error('Set AXPERF_BROWSER to a Chromium browser executable');
  const browser=await chromium.launch({headless:true,executablePath});
  try {
    const page=await browser.newPage({viewport:{width:1440,height:1100}});
    const failures=[];page.on('pageerror',e=>failures.push(e.message));
    page.on('dialog',async dialog=>{failures.push('Unexpected browser dialog: '+dialog.message());await dialog.dismiss();});
    await page.goto(process.argv[2],{waitUntil:'domcontentloaded'});
    await page.locator('.cam__name').first().waitFor();
    if(await page.locator('.cam__name').first().innerText()!=='<img src=x onerror=alert(1)>')throw new Error('Friendly name was not rendered as literal text');
    if(await page.locator('.cam__name img').count())throw new Error('Stored camera HTML was interpreted');
    await page.locator('.cam').first().click();
    if(await page.locator('#history-meta img').count())throw new Error('Scope metadata interpreted camera HTML');
    await page.locator('.monitor-state--warning').first().waitFor({timeout:15000});
    if(await page.locator('#monitor-recovery').isChecked())throw new Error('Automatic recovery unexpectedly enabled');
    if(!(await page.locator('.monitor-card').first().innerText()).includes('Independent probe arrival age'))throw new Error('Measurement scope missing');
    await page.screenshot({path:path.join(process.argv[3],'monitor-desktop.png'),fullPage:true});
    await page.setViewportSize({width:480,height:900});
    await page.screenshot({path:path.join(process.argv[3],'monitor-mobile.png'),fullPage:true});
    if(failures.length)throw new Error(failures.join('\n'));
    console.log('PASS: browser dashboard, literal hostile name, scoped history, one-second warning, recovery default-off, desktop/mobile rendering');
  } finally {await browser.close();}
})().catch(err=>{console.error(err);process.exitCode=1;});
