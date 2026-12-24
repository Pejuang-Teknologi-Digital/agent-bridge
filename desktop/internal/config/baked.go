package config

import "strings"

// Team defaults built into the binary (CI secrets AB_RELAY_URL / AB_TEAM_CODE):
//
//	go build -ldflags "-X agentbridge/internal/config.BakedRelayURL=$AB_RELAY_URL -X agentbridge/internal/config.BakedTeamCode=$AB_TEAM_CODE"
//
// The team code is then readable from the binary: keep the repo and its releases private.
// Empty in local builds: the relay fields are filled by hand.
var (
	BakedRelayURL string
	BakedTeamCode string
)

// Baked: both team defaults are present and usable.
func Baked() bool {
	u := strings.TrimSpace(BakedRelayURL)
	t := strings.TrimSpace(BakedTeamCode)
	return strings.HasPrefix(u, "https://") && len(t) >= 8 && len(t) <= 128
}
