// Which scenarios an invocation runs: all of the loaded suites, or the ids of --scenario (a comma separated list).
export function selectScenarios(modules, scenarioArgument) {
  const only = scenarioArgument ? new Set(scenarioArgument.split(',').map((id) => id.trim()).filter(Boolean)) : null;
  const selected = modules.flatMap(({ suite, scenarios }) => scenarios.filter((def) => !only || only.has(def.id)).map((def) => ({ suite, def })));
  const unknown = only ? [...only].filter((id) => !modules.some(({ scenarios }) => scenarios.some((def) => def.id === id))) : [];
  return { selected, unknown };
}
