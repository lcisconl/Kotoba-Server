# NMeCab (vendored)

- Origin: https://github.com/komutan/NMeCab, tag `v0.10.2`, commit `1a79a4fb7ac60dacce770b76a2a6c7e74a89098d`
  (`src/LibNMeCab`, without the upstream csproj and docs XML).
- Licence: NMeCab is GPL-2.0-or-later OR LGPL-2.1-or-later (see `COPYING`, `GPL`, `LGPL`); it is a port of
  MeCab (Taku Kudo / NTT, GPL/LGPL/BSD). Kotoba uses it under the **LGPL-2.1**. If a Kotoba image is ever
  distributed, this modified source must be offered with it.
- Why vendored: the NuGet binary needs the patches below (docs/backend-stack.md §2.1).

## Local patches (search for `KOTOBA PATCH`)

1. `Core/Viterbi.cs` `DoViterbi`: advance the UTF-8 byte cursor by 4 on a high surrogate that starts a valid
   pair and by 0 on its low surrogate. Upstream counted each UTF-16 unit separately (3 + 3 bytes), so after
   any supplementary-plane character (𠮟, 𩸽, emoji) every later lookup in the same parse was misaligned.
2. `Core/Viterbi.cs` `DoViterbi`: the UTF-8 copy of the input is rented from `ArrayPool<byte>` instead of
   `stackalloc`, which overflowed the stack on long input. Kotoba additionally parses at most ~1,000
   characters per call (sentence-split chunks).
