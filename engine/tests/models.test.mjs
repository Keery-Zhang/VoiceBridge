import assert from 'node:assert/strict';
import test from 'node:test';
import { stripNonSpeech, stripPreviewNonSpeech, stripTimestampedAnnotations } from '../models.mjs';

test('spoken text survives when asterisk-delimited sounds are removed', () => {
  assert.equal(stripNonSpeech('*clears throat*'), '');
  assert.equal(stripNonSpeech('**clearing her throat**.'), '');
  assert.equal(stripNonSpeech('*typing sounds* [pause] (mumbles)'), '');
  assert.equal(stripNonSpeech('*清喉咙*'), '');
  assert.equal(stripNonSpeech('I think *clears throat* we can start.'), 'I think we can start.');
  assert.equal(stripNonSpeech('I *really* mean it.'), 'I *really* mean it.');
});

test('the streaming preview hides unfinished sound annotations', () => {
  assert.equal(stripPreviewNonSpeech('I can *clears'), 'I can');
  assert.equal(stripPreviewNonSpeech('*clears throat*'), '');
  assert.equal(stripPreviewNonSpeech('I *really* mean it.'), 'I *really* mean it.');
});

test('annotation fragments are removed before speaker grouping', () => {
  const chunks = [{ text: 'I know ', timestamp: [0, 1] }, { text: '*clears ', timestamp: [1, 2] },
    { text: 'throat*', timestamp: [2, 3] }, { text: ' the answer.', timestamp: [3, 4] }];
  const result = stripTimestampedAnnotations(chunks);
  assert.deepEqual(result.map(({ timestamp }) => timestamp), chunks.map(({ timestamp }) => timestamp));
  assert.equal(result[1].text, ' '.repeat(chunks[1].text.length));
  assert.equal(result[2].text, ' '.repeat(chunks[2].text.length));
  assert.equal(stripNonSpeech(result.map(({ text }) => text).join('')), 'I know the answer.');
});
