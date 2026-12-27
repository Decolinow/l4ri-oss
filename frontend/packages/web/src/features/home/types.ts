import { msg } from '../../i18n';

export type HomeRisk = 'read' | 'low' | 'medium' | 'high';

export interface HomeConnection {
  configured: boolean;
  baseUrl: string | null;
  /** The last characters of the saved token. The token itself is never returned. */
  tokenHint: string | null;
  tokenSavedAt: string | null;
  status: string;
  lastSeenAt: string | null;
  unencrypted: boolean;
  /** `ip:port` (or `*:port`) the installation's network rule allows; absent when no rule limits it. */
  networkAllows?: string | null;
}

export interface HomeTestResult {
  status: string;
  version: string | null;
  timeZone: string | null;
  responseMilliseconds: number | null;
  entityCount: number | null;
  detail: string | null;
  updateRecommended: boolean;
}

export interface HomeEntity {
  entityId: string;
  name: string;
  area: string | null;
  domain: string;
  deviceClass: string | null;
  state: string;
  /** The unit of a measured value, as the home reports it. */
  unit?: string | null;
  risk: HomeRisk;
  raisedRisk: HomeRisk | null;
  suspiciousName: boolean;
  isNew: boolean;
}

export interface HomeLimits {
  actionsPerUserPerMinute: number;
  minEntityActionIntervalSeconds: number;
  approvalRequestsPerUserPerHour: number;
  loopThreshold: number;
  maxListedEntities: number;
  auditRetentionDays: number;
  nameMaxLength: number;
}

export interface HomeHistoryItem {
  id: string;
  at: string;
  userId: string | null;
  profile: string;
  channel: string;
  voice: boolean;
  voiceRecognized: boolean;
  entityId: string;
  action: string;
  risk: HomeRisk;
  result: string;
  stateBefore: string | null;
  stateAfter: string | null;
  detail: string | null;
  approvalId?: string | null;
}

export const STATUS_LABELS: Readonly<Record<string, string>> = {
  notConfigured: msg('Not connected'),
  connected: msg('Connected'),
  unreachable: msg('No answer'),
  tokenRejected: msg('Token refused'),
};

export const RISK_LABELS: Readonly<Record<string, string>> = {
  read: msg('Read only'),
  low: msg('Low risk'),
  medium: msg('Medium risk'),
  high: msg('High risk'),
};

export const PROFILE_LABELS: Readonly<Record<string, string>> = {
  adult: msg('Adult'),
  child: msg('Child'),
  guest: msg('Guest'),
};

/** The kinds the server only reads: no action runs on them, so no risk is chosen for them. */
export const READ_ONLY_DOMAINS: ReadonlySet<string> = new Set(['calendar', 'notify', 'geo_location']);

/** What was asked of a device, as the history says it. */
export const ACTION_LABELS: Readonly<Record<string, string>> = {
  read: msg('Looked at the state'),
  turn_on: msg('Turn on'),
  turn_off: msg('Turn off'),
  toggle: msg('Toggle'),
  lock: msg('Lock the door'),
  unlock: msg('Unlock'),
  open: msg('Open the latch'),
  open_cover: msg('Open cover'),
  close_cover: msg('Close cover'),
  stop_cover: msg('Stop cover'),
  set_cover_position: msg('Set position'),
  set_temperature: msg('Set temperature'),
  set_hvac_mode: msg('Set mode'),
  start: msg('Start cleaning'),
  pause: msg('Pause'),
  return_to_base: msg('Return to base'),
  volume_set: msg('Set volume'),
  media_play: msg('Play'),
  media_pause: msg('Pause playback'),
};

/** The kinds of device the home reports, in words. Read them through `domainLabel`, which never shows the code. */
export const DOMAIN_LABELS: Readonly<Record<string, string>> = {
  air_quality: msg('Air quality'),
  ai_task: msg('Artificial intelligence task'),
  assist_satellite: msg('Assistant satellite'),
  counter: msg('Counter'),
  date: msg('Date'),
  datetime: msg('Date and time'),
  event: msg('Event'),
  geo_location: msg('Place on the map'),
  group: msg('Group'),
  input_button: msg('Button'),
  input_datetime: msg('Date and time'),
  input_number: msg('Adjustable value'),
  input_select: msg('Option list'),
  input_text: msg('Text'),
  notify: msg('Notification'),
  plant: msg('Plant'),
  schedule: msg('Schedule'),
  stt: msg('Speech to text'),
  sun: msg('Sun'),
  tag: msg('Tag'),
  text: msg('Text'),
  time: msg('Time of day'),
  timer: msg('Timer'),
  tts: msg('Text to speech'),
  wake_word: msg('Wake word'),
  zone: msg('Zone'),
  image: msg('Picture'),
  image_processing: msg('Image recognition'),
  input_boolean: msg('Switch'),
  lawn_mower: msg('Lawn mower'),
  number: msg('Adjustable value'),
  remote: msg('Remote control'),
  select: msg('Option list'),
  alarm_control_panel: msg('Alarm'),
  automation: msg('Automation'),
  button: msg('Button'),
  calendar: msg('Home calendar'),
  camera: msg('Camera'),
  conversation: msg('Voice assistant'),
  device_tracker: msg('Device location'),
  humidifier: msg('Humidifier'),
  person: msg('Person'),
  siren: msg('Siren'),
  todo: msg('To-do list'),
  update: msg('Update available'),
  valve: msg('Valve'),
  water_heater: msg('Water heater'),
  weather: msg('Weather'),
  binary_sensor: msg('Sensor'),
  climate: msg('Climate'),
  cover: msg('Blind or gate'),
  fan: msg('Fan'),
  light: msg('Lamp'),
  lock: msg('Door lock'),
  media_player: msg('Media player'),
  scene: msg('Scene'),
  script: msg('Automation script'),
  sensor: msg('Sensor'),
  switch: msg('Switch'),
  vacuum: msg('Vacuum'),
};

export const domainLabel = (domain: string) => DOMAIN_LABELS[domain] ?? msg('Other kind of device');

/** The states the home reports; a number or a name of its own stays as it is. */
export const STATE_LABELS: Readonly<Record<string, string>> = {
  on: msg('On'),
  off: msg('Off'),
  disarmed: msg('Disarmed'),
  armed_home: msg('Armed at home'),
  armed_away: msg('Armed, nobody home'),
  triggered: msg('Alarm going off'),
  locked: msg('Lock closed'),
  unlocked: msg('Unlocked'),
  locking: msg('Locking'),
  unlocking: msg('Unlocking'),
  jammed: msg('Jammed'),
  open: msg('Is open'),
  closed: msg('Is closed'),
  opening: msg('Opening'),
  closing: msg('Closing now'),
  playing: msg('Playing'),
  paused: msg('Paused'),
  idle: msg('Idle'),
  standby: msg('Standby'),
  cleaning: msg('Cleaning'),
  docked: msg('Docked'),
  returning: msg('Returning'),
  heat: msg('Heating'),
  cool: msg('Cooling'),
  heat_cool: msg('Heating and cooling'),
  streaming: msg('Streaming'),
  recording: msg('Recording'),
  home: msg('At home'),
  not_home: msg('Away'),
  unavailable: msg('Unavailable'),
  unknown: msg('Unknown'),
};

/** Why a history line ended as it did, by the code or note the server records. */
export const DETAIL_LABELS: Readonly<Record<string, string>> = {
  confirmation_confirmed: msg('It was confirmed in a later message.'),
  confirmation_expired: msg('Nobody confirmed it in time, so nothing was done.'),
  confirmation: msg('A confirmation was asked for'),
  home_wrong_tool: msg('Nothing was done: the assistant asked for this action without the confirmation it needs. Ask again.'),
  home_read_only: msg('Nothing was done: Lari only reads this kind of device.'),
  home_limit: msg('A usage limit was reached'),
  home_not_configured: msg('No home is connected'),
  home_token_rejected: msg('The home refused the token'),
  home_offline: msg('The home was not answering'),
  home_not_granted: msg('The device is not available to this person'),
  home_not_found: msg('The home has no such device'),
  home_profile: msg('This person may not do that in the home'),
  home_approval_required: msg('It needs an approval. Ask again in the chat and it goes to the approvals.'),
  home_cannot_confirm: msg('It could not be confirmed there'),
  home_one_question: msg('Only one action is asked about at a time'),
};
