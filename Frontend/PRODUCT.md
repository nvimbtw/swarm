# Swarm dashboard product brief

## Product and users

Swarm is a project workspace for teams collaborating with local coding agents. This dashboard serves project members and operators who need to check backend connections and see Jira work associated with configured Swarm projects.

## Primary jobs

- Check whether the backend and connector sessions are reachable.
- Browse Jira issue summaries for a mapped project and open the source issue in Jira.
- Use the Admin page as a clearly labelled design preview while queue and session management remain unconnected.

## Facts and constraints

- Jira credentials stay on the backend; the Work page receives issue summaries from the dashboard API.
- Work projects come from persisted Swarm-to-Jira project mappings.
- The Work page is read-only. Jira remains the source of truth for status, type, assignee, and issue links.
- The dashboard has no login. Anyone who can reach the dashboard API can read summaries from mapped projects.
- The Admin page still uses fixture data and labels it as demo data.

## Non-goals and gaps

- Editing Jira issues from the dashboard.
- Dashboard sign-in or per-user Jira permissions.
- Replacing Jira workflow statuses with a dashboard-owned status model.

## Accessibility and success criteria

Target WCAG 2.2 AA. The Work page should expose loading, error, and empty states; keep controls labelled and keyboard accessible; preserve Jira links; paginate results; and contain narrow layouts without widening the page.
