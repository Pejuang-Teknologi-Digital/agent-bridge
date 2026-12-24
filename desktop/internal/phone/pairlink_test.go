package phone

import "testing"

func TestPairLinkRelayOnly(t *testing.T) {
	if got := PairLink(nil, 0, "ABCD-EFGH-JKMN", "https://r.example.com/x/ab"); got != "agentbridge://pair?c=ABCD-EFGH-JKMN&r=https%3A%2F%2Fr.example.com%2Fx%2Fab" {
		t.Fatal(got)
	}
	if got := PairLink([]string{"192.168.1.5"}, 4000, "C", ""); got != "agentbridge://pair?a=192.168.1.5:4000&c=C" {
		t.Fatal(got)
	}
}
