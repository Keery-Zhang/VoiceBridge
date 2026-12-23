import createTagger from 'wink-pos-tagger';

const tagger = createTagger();
const dependent = /^(?:because|although|though|unless|while|whereas|since|before|after|when|if|as long as|so that)\b/i;
const relative = /^(?:who|whom|whose|which|where|that)\b/i;
const modifier = /^(?:through|across|along|via|within|inside|outside|around|over|under|throughout|during|without|with|for|from|into|onto|by|of|to|using|including|such as|as well as)\b/i;
const clearStart = /^(?:and so|but then|however|nevertheless|meanwhile|in other words|on the other hand|finally|for example|for instance|first of all|so now|thank you)\b|^(?:thanks|yes|no|okay|ok|exactly)[.!?]*$/i;
const listCue = /\b(?:everything from|anything from|all the way from|rang(?:e|es|ed|ing) from|such as|things like|for example|namely)\b/i;
const hangingWord = /\b(?:a|an|the|of|to|and|or|my|your|our|their|his|her|its|from)\s*[.,;:!?]*["”’']*$/i;
const openModifier = /\b(?:inside|outside|through|across|along|around|over|under|within|into|onto|with|throughout)\s*[.,;:!?]*["”’']*$/i;
const lowerCommon = /^(?:new|existing|more|less|better|different|additional|another|other|further|smaller|larger|company|companies)$/i;

function head(text) {
  return text.replace(/^["“'‘\s]+/u, '').trim();
}

export function needsContinuation(text) {
  return hangingWord.test(text) &&
    !/[?!]["”’']*$|\b(?:where|whence)\b[^.!?]*\bfrom["”’'.]*$/i.test(text);
}

function firstWordLower(text) {
  const word = /\b[A-Z][a-z]+\b/u.exec(text);
  if (!word || /[\p{L}\p{N}]/u.test(text.slice(0, word.index))) return text;
  const item = tagger.tagSentence(text.slice(word.index))[0];
  if (!lowerCommon.test(word[0]) && !/^(?:IN|TO|DT|CC|PRP\$|VBG|JJ|RB|NN|NNS)$/.test(item?.pos)) return text;
  return text.slice(0, word.index) + word[0].toLowerCase() + text.slice(word.index + word[0].length);
}

function hasIndependentClause(text) {
  const normalized = head(text);
  const tokens = tagger.tagSentence(normalized);
  let subordinate = dependent.test(normalized);
  let seenSubject = false;
  for (let index = 0; index < tokens.length; index++) {
    const { value, pos } = tokens[index];
    if (value === ',') {
      if (subordinate) {
        subordinate = false;
        seenSubject = false;
      }
      continue;
    }
    if (index > 0 && seenSubject && /^(?:who|whom|whose|which|where|that)$/i.test(value)) {
      subordinate = true;
      seenSubject = false;
      continue;
    }
    if (/^(?:MD|VBD|VBP|VBZ)$/.test(pos) && (seenSubject || index === 0) && !subordinate)
      return true;
    if (/^(?:NN|NNS|NNP|NNPS|PRP|EX)$/.test(pos) ||
        (index === 0 && /^(?:this|that|these|those)$/i.test(value))) seenSubject = true;
  }
  return false;
}

export function startsIndependentClause(text) {
  const beginning = head(text);
  return clearStart.test(beginning) || hasIndependentClause(beginning);
}

export function reviewJoin(previous, next) {
  const tail = head(next);
  if (!tail || /(?:[?!…]|\.{2,})["”’']*$/.test(previous) || /[?!]["”’']*$/.test(tail)) return null;
  const context = previous.slice(-320);
  const inList = listCue.test(context);
  const hanging = needsContinuation(previous);
  const completesModifier = modifier.test(tail) || relative.test(tail) || dependent.test(tail);
  if (!hanging && !completesModifier && !inList) return null;
  if (startsIndependentClause(tail)) return null;

  const clean = previous.replace(/(?<!\.)\.(["”’']*)$/u, '$1');
  const comma = inList && !hanging && !completesModifier && !openModifier.test(previous) &&
    !/^(?:and|or)\b/i.test(tail) && !/[,;:]$/.test(clean);
  return { previous: clean + (comma ? ',' : ''), next: firstWordLower(next) };
}
