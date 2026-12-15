/**
 * Host half of the auto-continue bundle. All behavior lives in the Client
 * module (client.js): the client `sessions` service can already observe turn
 * events and submit prompts, so no Host service is needed. This empty apply
 * keeps the bundle a valid Cordis plugin row.
 */
export function apply() {}
