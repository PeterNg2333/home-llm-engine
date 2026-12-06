const { test } = require('node:test');
const assert = require('node:assert/strict');
const { readFileSync } = require('node:fs');
const { resolve } = require('node:path');
const { runInNewContext } = require('node:vm');

const source = readFileSync(resolve(__dirname, '../../src/HomeLlm.App/ui/format.js'), 'utf8');
const hkd = runInNewContext(source + '\nhkd;');

test('converts USD estimates into explicitly labelled HKD amounts', () => {
  assert.equal(hkd(1), 'HK$7.80');
  assert.equal(hkd(1000), 'HK$7,800.00');
  assert.equal(hkd(0), 'HK$0.00');
});

test('keeps small local inference costs visible', () => {
  assert.equal(hkd(0.00048), 'HK$0.003744');
  assert.equal(hkd(0.01), 'HK$0.078');
  assert.equal(hkd(0.00000001), '<HK$0.000001');
});

test('distinguishes unavailable amounts from zero', () => {
  for (const value of [null, undefined, NaN, Infinity]) assert.equal(hkd(value), '–');
});
