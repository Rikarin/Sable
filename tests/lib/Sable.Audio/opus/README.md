Excerpts of the Opus test vectors of RFC 6716 (Appendix A.4) as RFC 8251
updates them, opus_testvectors-rfc8251.tar.gz from https://opus-codec.org/,
cut by `tools/conformance/audio/opus_excerpts.py`. Each file is a run of a
vector's packets as the vector has them: a big-endian length, the encoder's
final range, the packet. The vectors are distributed by the Xiph.Org
Foundation with the reference implementation, whose code RFC 6716 publishes
under the Simplified BSD License.

`tone.bit` is no vector's: 200 ms of a sine of 440 Hz in one channel, as the
reference implementation codes it in CELT packets of 20 ms, written the same
way by `tools/conformance/audio/opus_tone.py`.

`recovery-mono.bit` and `recovery-stereo.bit` are a made-up voice as the
reference implementation codes it in SILK with forward error correction,
written by `tools/conformance/audio/opus_recovery.py`, which prints what the
reference makes of them with every third packet lost.
