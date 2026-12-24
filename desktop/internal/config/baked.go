package config

import "strings"

// Optional private team build: relay and team code built into the binary (AB_RELAY_URL / AB_TEAM_CODE):
//
//	go build -ldflags "-X agentbridge/internal/config.BakedRelayURL=$AB_RELAY_URL -X agentbridge/internal/config.BakedTeamCode=$AB_TEAM_CODE"
//
// The team code is then readable from the binary: such a build must never leave the team.
// Empty in public builds (CI, releases): teams paste their invite code (internal/invite) once.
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
