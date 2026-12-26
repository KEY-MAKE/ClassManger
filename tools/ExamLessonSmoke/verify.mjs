// 使用从 docs/examples 读取的本地样板。仅开发复测需要 Node.js、Playwright 与 Edge。
import { createRequire } from 'node:module';
import { mkdtemp, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';
import assert from 'node:assert/strict';

const require = createRequire(join(process.cwd(), 'package.json'));
const { chromium } = require('playwright');
const browser = await chromium.launch({channel:'msedge', headless:true, args:['--disable-background-networking']});
const temp = await mkdtemp(join(tmpdir(), 'cm-lesson-'));
try {
  const page = await browser.newPage({viewport:{width:1366, height:768}, offline:true});
  const open = url => page.goto(url, {waitUntil:'domcontentloaded', timeout:90000});
  const errors = [];
  page.on('pageerror', error => errors.push(error.message));
  const id = key => page.locator('#' + key);
  const click = key => id(key).click();
  const close = () => page.keyboard.press('Escape');
  const popupButton = name => id('popup').getByText(name, {exact:true}).click();
  await open(new URL('../../docs/examples/英语互动讲评.html', import.meta.url).href);
  assert.match(await id('groups').innerText(), /语言运用 · 第一节 · 完形填空/);
  assert.match(await id('groups').innerText(), /语言运用 · 第二节 · 语法填空/);
  assert(await id('answer').isHidden());
  await page.locator('#right .choice').first().click();
  await click('show');
  assert.equal(await page.locator('.evidence').count(), 1);
  await click('review');
  await popupButton('错题');
  assert.equal(await id('popup').locator('input').count(), 1);
  await close();
  await click('show');

  await page.locator('#left .word').filter({hasText:/^reflection$/i}).first().click();
  await id('wordCard').getByText('加入生词本').click();
  await click('sentences');
  await popupButton('显示全部');
  assert.match(await id('popup').innerText(), /the trees/);
  await close();
  await click('key');
  await id('popup').getByRole('button', {name:/56/}).click();
  assert.equal(await page.locator('.blank.solved').count(), 1);
  await click('fillAll');
  assert.equal(await page.locator('.blank.solved').count(), 2);

  await click('proofread');
  const input = id('popup').locator('textarea').last();
  const original = await input.inputValue();
  await input.fill('___987___');
  await popupButton('保存校对');
  assert(await id('popup').isVisible());
  await input.fill(original + ' 校对完成');
  await popupButton('保存校对');
  await click('pen');
  const note = '课堂批注 </script><b>须原样显示</b>';
  await id('popup').locator('textarea').fill(note);
  await popupButton('保存笔记');
  const download = page.waitForEvent('download');
  await click('save');
  const copy = join(temp, '教师批注.html');
  await (await download).saveAs(copy);
  await open(pathToFileURL(copy).href);
  await click('words');
  assert.match(await id('popup').innerText(), /reflection/);
  await close();
  await id('groups').getByText('语法填空').click();
  assert((await id('right').innerText()).includes(note));
  assert.match(await id('left').innerText(), /校对完成/);
  assert.equal(await page.locator('.blank.solved').count(), 0);

  await open(new URL('../../docs/examples/阅读讲评样板.html', import.meta.url).href);
  await id('left').evaluate(n => n.scrollTop = 200);
  const top = () => id('left').evaluate(n => n.scrollTop);
  const before = await top();
  assert(before > 0);
  await click('show');
  await page.keyboard.press('ArrowRight');
  assert.equal(await top(), before);
  await click('next');
  assert.equal(await top(), 0);
  assert.deepEqual(errors, []);
  console.log('互动讲评离线测试通过');
} finally {
  await browser.close();
  await rm(temp, {recursive:true, force:true});
}
