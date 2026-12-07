package main

import (
	"encoding/hex"
	"encoding/json"
	"fmt"
	"os"

	resource "github.com/envoyproxy/go-control-plane/pkg/resource/v3"
	testresource "github.com/envoyproxy/go-control-plane/pkg/test/resource/v3"
	"google.golang.org/protobuf/proto"
)

type envoyReplayFixture struct {
	UpstreamCommit string                `json:"upstreamCommit"`
	Inputs         envoyReplayInputs     `json:"inputs"`
	Snapshots      []envoyReplaySnapshot `json:"snapshots"`
}

type envoyReplayInputs struct {
	Mode          string   `json:"mode"`
	BasePort      uint32   `json:"basePort"`
	UpstreamPort  uint32   `json:"upstreamPort"`
	Clusters      int      `json:"clusters"`
	HTTPListeners int      `json:"httpListeners"`
	TCPListeners  int      `json:"tcpListeners"`
	Versions      []string `json:"versions"`
}

type envoyReplaySnapshot struct {
	Version   string                       `json:"version"`
	Resources map[string]map[string][]byte `json:"resources"`
}

func runEnvoyReplay(args []string) error {
	if len(args) != 2 {
		return fmt.Errorf("usage: resource-oracle envoy-replay <upstream-commit> <output-json>")
	}
	if commit, err := hex.DecodeString(args[0]); err != nil || len(commit) != 20 {
		return fmt.Errorf("upstream-commit must be a 40-digit hexadecimal Git commit")
	}
	inputs := envoyReplayInputs{
		Mode:          testresource.Delta,
		BasePort:      9000,
		UpstreamPort:  8080,
		Clusters:      2,
		HTTPListeners: 2,
		TCPListeners:  1,
		Versions:      []string{"v1", "v2", "v3"},
	}
	fixture := envoyReplayFixture{UpstreamCommit: args[0], Inputs: inputs}
	for _, version := range inputs.Versions {
		revision, err := generateEnvoyReplaySnapshot(inputs, version)
		if err != nil {
			return fmt.Errorf("snapshot %s: %w", version, err)
		}
		fixture.Snapshots = append(fixture.Snapshots, revision)
	}
	output, err := json.MarshalIndent(fixture, "", "  ")
	if err != nil {
		return err
	}
	return os.WriteFile(args[1], append(output, '\n'), 0o644)
}

func generateEnvoyReplaySnapshot(inputs envoyReplayInputs, version string) (envoyReplaySnapshot, error) {
	generator := testresource.TestSnapshot{
		Xds:              inputs.Mode,
		Version:          version,
		BasePort:         inputs.BasePort,
		UpstreamPort:     inputs.UpstreamPort,
		NumClusters:      inputs.Clusters,
		NumHTTPListeners: inputs.HTTPListeners,
		NumTCPListeners:  inputs.TCPListeners,
	}
	snapshot := generator.Generate()
	result := envoyReplaySnapshot{Version: version, Resources: make(map[string]map[string][]byte)}
	if err := snapshot.Consistent(); err != nil {
		return result, err
	}
	for _, typeURL := range []string{resource.ScopedRouteType, resource.VirtualHostType,
		resource.RuntimeType, resource.SecretType, resource.ExtensionConfigType} {
		if len(snapshot.GetResources(typeURL)) != 0 {
			return result, fmt.Errorf("%s: expected an empty optional resource family", typeURL)
		}
	}
	for _, family := range []struct {
		typeURL string
		count   int
	}{
		{resource.ClusterType, generator.NumClusters},
		{resource.EndpointType, generator.NumClusters},
		{resource.ListenerType, generator.NumHTTPListeners + generator.NumTCPListeners},
		{resource.RouteType, generator.NumHTTPListeners},
	} {
		items := snapshot.GetResources(family.typeURL)
		if len(items) != family.count {
			return result, fmt.Errorf("%s: expected %d resources, got %d", family.typeURL, family.count, len(items))
		}
		payloads := make(map[string][]byte, len(items))
		for name, message := range items {
			payload, err := (proto.MarshalOptions{Deterministic: true}).Marshal(message)
			if err != nil {
				return result, fmt.Errorf("%s %s: %w", family.typeURL, name, err)
			}
			if len(payload) == 0 {
				return result, fmt.Errorf("%s %s: empty protobuf payload", family.typeURL, name)
			}
			payloads[name] = payload
		}
		// encoding/json sorts both map levels and encodes each payload as base64.
		result.Resources[family.typeURL] = payloads
	}
	return result, nil
}
