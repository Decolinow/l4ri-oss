import { t, msg } from '../../../i18n';
/**
 * Every string of the job progress card. `{stage}`, `{percent}` and `{message}` are replaced when the text is used. A host overrides any of
 * them with the `jobLabels` of `MediaViewerProvider` or the `labels` prop of `MediaJobProgressCard`.
 */
export interface MediaJobLabels {
  /** Accessible name of the card region. */
  region: string;
  /** Heading while the job runs; `{stage}` is the translated stage. */
  running: string;
  failed: string;
  canceled: string;
  /** Heading of a running job that has not reported for a long while (see `stalled` on `MediaJobProgress`). */
  stalled: string;
  dismiss: string;
  cancel?: string;
  /** Accessible text of the progress bar with a known percent. */
  progressValue: string;
  /** Accessible text of the bar when the percent is not known. */
  progressUnknown: string;
  /** Names for the stages the host reports, by stage value; a stage with no entry is shown as sent. */
  stages: Record<string, string>;
}

export const defaultMediaJobLabels: Readonly<MediaJobLabels> = Object.freeze({
  region: msg('Job progress'),
  running: msg('Working on it: {stage}'),
  failed: msg('This job did not finish.'),
  canceled: msg('This job was canceled.'),
  stalled: msg('This job has stopped reporting progress. It may have been interrupted.'),
  dismiss: msg('Dismiss'),
  cancel: msg('Cancel'),
  progressValue: msg('{percent} percent complete'),
  progressUnknown: msg('In progress'),
  stages: Object.freeze({
    queued: msg('Waiting in line'),
    running: msg('Generating'),
    intake: msg('Checking your files'),
    screen: msg('Checking the script'),
    character: msg('Creating the character'),
    keyframes: msg('Drawing the scenes'),
    motion: msg('Bringing the scenes to life'),
    assemble: msg('Editing the video'),
    verify: msg('Reviewing the result'),
    voice: msg('Creating the voice'),
    lipsync: msg('Animating the video'),
    compose: msg('Putting it together'),
    publish: msg('Saving the result'),
    deliver: msg('Sending the result'),
  }) as Record<string, string>,
});

/** Merges host overrides over the defaults; the stage names merge one by one so a host can rename a single stage. */
export function resolveJobLabels(...overrides: Array<Partial<MediaJobLabels> | undefined>): MediaJobLabels {
  // The defaults are read in the language of the person; what a host passes is shown as given.
  const translate = (labels: object) => Object.fromEntries(Object.entries(labels).map(([key, value]) => [key, typeof value === 'string' ? t(value) : value]));
  const merged = { ...translate(defaultMediaJobLabels), stages: translate(defaultMediaJobLabels.stages) } as unknown as MediaJobLabels;
  for (const override of overrides) {
    if (!override) continue;
    const { stages, ...rest } = override;
    Object.assign(merged, rest);
    if (stages) merged.stages = { ...merged.stages, ...stages };
  }
  return merged;
}
