package phone

import (
	"encoding/hex"
	"testing"
)

// Golden vectors produced by a C# program with Tepi's Phone.cs crypto functions copied verbatim
// (Derive/Sub/Mac/Seal with a fixed IV 00..0f, PhoneRelay.LinkId), compiled with .NET Framework csc.
const (
	goldKey      = "320e672e98e46d27a378a5a243910ac1835153d3287a16735fbab629afd215d1"
	goldEnc      = "a45a58b3205a50665cbe36d90bbf5cda7012df38e3ecda629f86b0f20b978edb"
	goldMacKey   = "a28afef1b32b938a2beb720544e4f42ee9d01789ca06ed1afc13e67ba2abb2c2"
	goldSeal1    = "AAECAwQFBgcICQoLDA0ODxEQvBODRXijoO/VqbcQqZE="
	goldSeal2    = "AAECAwQFBgcICQoLDA0OD46cujP0P/XoTqILR8RfNMP9x00lfwLnWY6UwgvnMBA+JVWXiWSenwl8h8sPArJLIkgfPy8HlD2JPpjtFfHU4g9rv+ZEiSi+FVAzvdPBgdEv"
	goldReqMac   = "2599e2cb73412f4277ea7361dfa51a6858c6dc3b82b26c103331c7e958d29d77"
	goldReplyMac = "5f76c74699b921940c5770ba5dc239299a29ebc4a374ca6658c1a5cd3551f473"
	goldLinkID   = "28b2d28c5601a67dce58892689d1e9c5"
	plain1       = `{"since":-1}`
	plain2       = "{\"answers\":{\"Bahasa?\":\"C#, TypeScript\"},\"id\":7,\"x\":\"Halo \u2713 \u00fcn\u00ef\"}"
	nonce        = "00112233445566778899aabbccddeeff"
)

func iv() []byte {
	b := make([]byte, 16)
	for i := range b {
		b[i] = byte(i)
	}
	return b
}

func TestGoldenVectors(t *testing.T) {
	k := Derive("ABCD-EFGH-JKMN")
	if hex.EncodeToString(k) != goldKey {
		t.Fatalf("derive: %x", k)
	}
	// Dashes and case do not matter (the phone upper-cases)
	if hex.EncodeToString(Derive("abcdefghjkmn")) != goldKey {
		t.Fatal("derive must ignore dashes/case")
	}
	if hex.EncodeToString(Sub(k, "enc")) != goldEnc || hex.EncodeToString(Sub(k, "mac")) != goldMacKey {
		t.Fatal("subkeys")
	}
	if s := SealIV(k, plain1, iv()); s != goldSeal1 {
		t.Fatalf("seal1 %s", s)
	}
	if s := SealIV(k, plain2, iv()); s != goldSeal2 {
		t.Fatalf("seal2 %s", s)
	}
	if m := Mac(k, Signed("/phone/events", "1700000000000", nonce, goldSeal1)); m != goldReqMac {
		t.Fatalf("req mac %s", m)
	}
	if m := ReplyMac(k, nonce, goldSeal2); m != goldReplyMac {
		t.Fatalf("reply mac %s", m)
	}
	if id := LinkID("c2VjcmV0LXNlY3JldC1zZWNyZXQtc2VjcmV0LXNlY3JldA=="); id != goldLinkID {
		t.Fatalf("link id %s", id)
	}
	for _, c := range []struct{ sealed, want string }{{goldSeal1, plain1}, {goldSeal2, plain2}} {
		got, err := Open(k, c.sealed)
		if err != nil || got != c.want {
			t.Fatalf("open %q %v", got, err)
		}
	}
}

func TestSealRoundTripAndTamper(t *testing.T) {
	k := Derive("ABCD-EFGH-JKMN")
	for _, p := range []string{"", "x", "0123456789abcdef", plain2} {
		s := Seal(k, p)
		got, err := Open(k, s)
		if err != nil || got != p {
			t.Fatalf("round trip %q: %q %v", p, got, err)
		}
	}
	if _, err := Open(k, "AAAA"); err == nil {
		t.Fatal("short accepted")
	}
	if _, err := Open(Derive("ZZZZ-ZZZZ-ZZZZ"), goldSeal1); err == nil {
		// Wrong key almost always breaks the padding; the MAC is the real guard anyway
		t.Log("wrong key happened to unpad")
	}
}
