# Reporting a problem from an unattended run

An evaluation, a batch or a background job has nobody to ask when a tool keeps failing or data is missing. `report_problem` lets the agent record that.

It is off by default: set `AllowProblemReports` on the agent (the *Problem reports* switch in the agent editor, `allowProblemReports` in the admin API). The tool is then offered only in a run that cannot ask the user anything, that is, one whose request has `AllowsUserQuestions` false. Listing `report_problem` in the agent's tools changes nothing.

- The tool takes a `description`, a `category` (`tool`, `data`, `instruction`, `permission` or `other`) and, for a broken tool, its `toolName`. A run records at most 3 reports.
- The `description` is cut at 500 characters. Secrets with a recognizable shape are masked, and a description that still looks like it holds one is refused.
- Reports are kept per tenant in `IProblemReportStore` (in memory, or the `problem_reports` collection of MongoDB; the PostgreSQL persistence keeps them in memory). Reports of the same agent, category and tool whose text differs only in numbers, case and punctuation are one group, with a count and the first and last time.
- `GET api/admin/agent-problems?limit=` lists the groups, last reported first, for a user with `lari.agents.manage`.
- The answer to the agent is fixed: nobody reads or answers during the run. Nothing is notified and the run's result does not change.
- It is `ReadOnly` and needs no approval.
