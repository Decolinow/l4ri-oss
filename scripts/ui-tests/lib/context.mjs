// The context of a UI run: the API harness context (client, providers, cleanup registry, base data) extended with the browser settings and the
// cost guard. The API client logs in once and hands the token to every browser context, so a run spends a handful of the 10 logins per minute.
import { Context } from '../../real-tests/lib/context.mjs';
import { EndScenario, SKIPPED } from '../../real-tests/lib/report.mjs';

export class UiContext extends Context {
  constructor({ client, args, ui }) {
    super({ client, args });
    this.ui = ui;
    this.modelRuns = 0;
    this.maxModelRuns = ui.maxModelRuns;
    this.uiLocale = ui.locale;
  }

  /** The cost guard: every scenario that starts a model run asks first; a run over the budget of this invocation ends the scenario as skipped. */
  reserveModelRun(t, count = 1) {
    if (this.modelRuns + count > this.maxModelRuns) throw new EndScenario(SKIPPED, `the cost guard allows ${this.maxModelRuns} model runs per invocation and ${this.modelRuns} were used (raise --max-model-runs)`);
    this.modelRuns += count;
    t.usage.runs += count;
  }
}
