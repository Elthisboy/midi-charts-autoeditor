"""Spanish pronunciation for the lipsync (MidiLyricEditor addition, not part of upstream yarg-lipsync).

Spanish spelling is almost phonetic, so a few rules turn a sung word into the same ARPAbet-like phonemes
CMUdict gives English words (phonemes.PHONEMES): the network and the rules then lay mouth shapes on them
exactly as they do for English.

    vowels      a AA · e EH · i IY · o OW · u UW (accents only mark stress: á = a ...)
    diphthongs  ai/ay AY · ei/ey EY · oi/oy OY · au AW · ou OW · eu EH+UW
                i/u before another vowel are glides: ie -> Y EH, ua -> W AA, ui -> W IY; í and ú are full
                vowels (hiatus: "dí-a"), and so is every vowel the chart puts on a syllable of its own
    c           ca co cu -> K · ce ci -> S (Latin American seseo) · ch -> CH
    qu          que qui -> K (silent u)
    g           ga go gu -> G · ge gi -> HH (the Spanish j) · gue gui -> G (silent u) · güe güi -> G W
    j -> HH · h silent · ll -> Y · y + vowel -> Y, otherwise the vowel i ("hoy", "muy", "y")
    ñ -> N Y · rr / r -> R · z -> S · v / b -> B · x -> K S (S at the start, HH in México, Texas ...)
    n before b, p, v, m -> M ("un beso", "invierno")

The lyric's syllables ("co-ra-zón", with "-" / "=" joining them and "+" carrying a syllable over a pitch
change, as Rock Band charts write them) are kept: every phoneme belongs to the syllable its letters are in,
so a consonant that closes a syllable stays its coda and one that opens the next is that syllable's onset.
Letters still look across the syllable split for their context ("ac-ción" -> K | S).

Limits: one accent for all of Spanish (seseo, yeísmo, no distinction of b/v or of the soft d, g, b
between vowels), no stress, and a word the chart splits differently from how it is sung is laid out as
written. English words inside a Spanish song are read with CMUdict when they are in ENGLISH_WORDS.
"""

from __future__ import annotations

import re
import unicodedata

VOWEL_PHONEME = {"a": "AA", "e": "EH", "i": "IY", "o": "OW", "u": "UW"}
DIPHTHONG_PHONEMES = {"ai": ["AY"], "ei": ["EY"], "oi": ["OY"], "au": ["AW"], "ou": ["OW"], "eu": ["EH", "UW"]}
VOWEL_LETTERS = "aeiouáéíóúü"
WEAK_LETTERS = "iuü"  # unaccented i / u: glides next to another vowel
FRONT_LETTERS = "eiéí"  # c and g soften before these
SPANISH_ONLY_CHARS = "ñáéíóúü¿¡"

# Words of English often sung inside Spanish songs (none of them is also a Spanish word): CMUdict reads them.
ENGLISH_WORDS = {
    "baby", "babe", "yeah", "love", "lover", "party", "sexy", "crazy", "girl", "boy", "honey", "money",
    "feeling", "remix", "beat", "flow", "show", "bye", "hey", "wow", "okay", "ok", "rock", "roll", "rap",
    "hip", "hop", "swing", "sorry", "please", "lady", "nice", "cool", "night", "light", "dance", "fire",
    "forever", "never", "yes", "you", "the", "and", "my", "your", "with", "what", "why", "everybody",
    "people", "world", "high", "tonight", "good", "bad", "kiss", "sweet", "shake", "move", "body", "dj",
}

# Words that tell the languages apart in a song's lyrics (none is common in the other language: "me" is a word
# of both, and "la" is sung as la-la-la in any of them).
SPANISH_MARKERS = {
    "que", "de", "el", "los", "las", "en", "y", "te", "se", "mi", "tu", "por", "con", "para",
    "una", "es", "lo", "pero", "como", "más", "mas", "yo", "quiero", "amor", "corazón", "todo", "nada", "ya",
    "porque", "cuando", "esta", "este", "eso", "hay", "del", "al", "sin", "sus", "nos", "vida", "tú", "sí",
    "qué", "está", "estoy", "eres", "soy", "muy", "otra", "vez", "noche", "hasta", "donde", "ella", "él",
}
ENGLISH_MARKERS = {
    "the", "and", "you", "to", "of", "my", "it", "is", "your", "that", "be", "on", "we", "what", "don't",
    "all", "with", "this", "can", "know", "just", "like", "but", "it's", "i'm", "for", "are", "was", "i",
    "love", "baby", "yeah", "when", "never", "got", "now", "she", "he", "they", "want", "will", "have",
    "can't", "there", "time", "out", "up", "down", "way", "night", "feel", "go",
}


def _clean(word: str) -> str:
    """Lower case, letters only (Spanish ones kept, also when written as letter + combining accent)."""
    return "".join(ch for ch in unicodedata.normalize("NFC", word).lower() if ch.isalpha() or ch == "'")


def use_spanish(word: str, language: str) -> bool:
    """Whether a word of a song in `language` is read with the Spanish rules."""
    cleaned = _clean(word).strip("'")
    if not cleaned:
        return False
    if language == "es":
        return cleaned not in ENGLISH_WORDS
    return any(ch in SPANISH_ONLY_CHARS for ch in cleaned)


def _is_vowel(ch: str) -> bool:
    return ch != "" and ch in VOWEL_LETTERS


def _base(ch: str) -> str:
    """The vowel without its accent or diaeresis."""
    return unicodedata.normalize("NFD", ch)[0]


def _vowel_group_phonemes(group: str) -> list[tuple[str, str]]:
    """("C" | "V", phoneme) for the vowel letters sung together on one syllable."""
    out: list[tuple[str, str]] = []
    while len(group) > 1 and group[0] in WEAK_LETTERS:  # rising diphthong: the glide is a consonant
        out.append(("C", "Y" if group[0] == "i" else "W"))
        group = group[1:]
    index = 0
    while index < len(group):
        vowel = _base(group[index])
        following = group[index + 1] if index + 1 < len(group) else ""
        if following and following in WEAK_LETTERS and group[index] in "aeoáéó":
            out.extend(("V", phoneme) for phoneme in DIPHTHONG_PHONEMES[vowel + _base(following).replace("ü", "u")])
            index += 2
            continue
        out.append(("V", VOWEL_PHONEME[vowel]))
        index += 1
    return out


def word_phonemes(syllable_texts: list[str]) -> list[list[tuple[str, str]]]:
    """For each syllable of one word, its ("C" | "V", phoneme) list."""
    letters: list[str] = []
    owner: list[int] = []
    for index, text in enumerate(syllable_texts):
        for ch in _clean(text).replace("'", ""):
            letters.append(ch)
            owner.append(index)
    word = "".join(letters)
    result: list[list[tuple[str, str]]] = [[] for _ in syllable_texts]

    def at(position: int) -> str:
        return letters[position] if 0 <= position < len(letters) else ""

    # "y" is the vowel i unless a vowel follows it ("yo", "ma-yo" against "hoy", "rey-na", "y")
    vowelish = [(ch in VOWEL_LETTERS) or (ch == "y" and not _is_vowel(at(position + 1)))
                for position, ch in enumerate(letters)]

    position = 0
    while position < len(letters):
        ch = letters[position]
        syllable = owner[position]
        if vowelish[position]:
            # the vowels sung together: a run of vowel letters inside this syllable (a silent h does not break it)
            group = ""
            while position < len(letters) and owner[position] == syllable and (
                    vowelish[position] or (letters[position] == "h" and group and position + 1 < len(letters)
                                           and vowelish[position + 1] and owner[position + 1] == syllable)):
                if letters[position] != "h":
                    group += "i" if letters[position] == "y" else letters[position]
                position += 1
            result[syllable].extend(_vowel_group_phonemes(group))
            continue
        following = at(position + 1)
        sounds: list[str] = []
        step = 1
        if ch == "c":
            if following == "h":
                sounds, step = ["CH"], 2
            else:
                sounds = ["S"] if following in FRONT_LETTERS and following else ["K"]
        elif ch == "q":
            sounds = ["K"]
            if following == "u" and at(position + 2) in FRONT_LETTERS and at(position + 2):
                step = 2  # the u of que / qui is silent
        elif ch == "g":
            if following == "u" and at(position + 2) in FRONT_LETTERS and at(position + 2):
                sounds, step = ["G"], 2  # gue / gui: silent u
            elif following and following in FRONT_LETTERS:
                sounds = ["HH"]
            else:
                sounds = ["G"]  # güe / güi: the ü is read as a glide W by the vowel group
        elif ch == "h":
            sounds = []
        elif ch == "l":
            if following == "l":
                sounds, step = ["Y"], 2
            else:
                sounds = ["L"]
        elif ch == "r":
            sounds, step = ["R"], 2 if following == "r" else 1
        elif ch == "n":
            sounds = ["M"] if following and following in "bpvm" else ["N"]
        elif ch == "ñ":
            sounds = ["N", "Y"]
        elif ch == "x":
            if position == 0:
                sounds = ["S"]
            elif re.match(r"(m[eé]x|oax|tex)", word):
                sounds = ["HH"]
            else:
                sounds = ["K", "S"]
        elif ch == "s":
            if following == "h":
                sounds, step = ["SH"], 2
            else:
                sounds = ["S"]
        else:
            sounds = {"b": ["B"], "v": ["B"], "d": ["D"], "f": ["F"], "j": ["HH"], "k": ["K"], "m": ["M"],
                      "p": ["P"], "t": ["T"], "w": ["W"], "y": ["Y"], "z": ["S"]}.get(ch, [])
        for sound in sounds:
            previous = result[syllable][-1] if result[syllable] else None
            if previous != ("C", sound):  # a doubled letter is said once ("cc" is K S, so it stays)
                result[syllable].append(("C", sound))
        position += step
    return result


def assign_word(syllables) -> bool:
    """Gives the phonemes of one word to its syllables (phonemes.Syllable): consonants before the first
    vowel are the onset, the vowels the nucleus, the consonants after the last vowel the coda. Returns
    whether the word had any vowel."""
    any_vowel = False
    for syllable, sounds in zip(syllables, word_phonemes([syllable.text for syllable in syllables])):
        vowel_indexes = [index for index, (kind, _) in enumerate(sounds) if kind == "V"]
        if not vowel_indexes:
            syllable.onset = [sound for _, sound in sounds]
            syllable.vowels, syllable.coda = [], []
            continue
        any_vowel = True
        syllable.onset = [sound for _, sound in sounds[:vowel_indexes[0]]]
        syllable.vowels = [sound for kind, sound in sounds if kind == "V"]
        syllable.coda = [sound for _, sound in sounds[vowel_indexes[-1] + 1:]]
    return any_vowel


def word_list(notes) -> list[str]:
    """The sung words of the notes (lyric syllables joined by - and =)."""
    from .phonemes import collect_syllables
    words: list[str] = []
    current = ""
    for syllable in collect_syllables(notes):
        current += syllable.text
        if not syllable.joins_next:
            words.extend(part for part in current.split() if part)
            current = ""
    if current:
        words.extend(current.split())
    return words


def language_from_ini(value: str | None) -> str | None:
    """'es' / 'en' from song.ini's language key ("Spanish", "Español", "es-MX", "English" ...)."""
    if not value:
        return None
    text = unicodedata.normalize("NFD", value.strip().lower())
    text = "".join(ch for ch in text if unicodedata.category(ch) != "Mn")
    if re.match(r"^(es\b|es[-_]|spa|espan|castellano)", text):
        return "es"
    if re.match(r"^(en\b|en[-_]|eng|ingl)", text):
        return "en"
    return None


def detect_language(notes, ini_language: str | None = None) -> tuple[str, str, dict]:
    """(language, why, scores): song.ini's language when it names Spanish or English, else the lyrics:
    Spanish marker words and letters against English ones. English when nothing points to Spanish."""
    from_ini = language_from_ini(ini_language)
    words = [_clean(word).strip("'") for word in word_list(notes)]
    words = [word for word in words if word]
    spanish = sum(word in SPANISH_MARKERS for word in words) + 2 * sum(
        any(ch in SPANISH_ONLY_CHARS for ch in word) for word in words)
    english = sum(word in ENGLISH_MARKERS for word in words)
    scores = {"words": len(words), "spanish": spanish, "english": english}
    if from_ini:
        return from_ini, "song.ini", scores
    if spanish > english and spanish >= 3:
        return "es", "letra", scores
    return "en", "letra", scores
