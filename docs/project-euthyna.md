# Project Euthyna, and where this work fits

Project Euthyna builds a structured record of what representatives actually do,
drawn from official government primary sources, and gives people the means to
act on what they see. It serves people at
[projecteuthyna.com](https://projecteuthyna.com) and in apps for iOS and
Android. The record covers Congress (members, legislation, nominations, votes
and committees), state legislatures, and cities, starting with Seattle.

This document describes the system the social media platform joins. It changes
as that system does.

## The system

```mermaid
flowchart LR
  src[Official primary sources<br/>e.g. congress.gov] --> ingest[Ingestion]
  ingest --> kb[(Knowledge base<br/>Dataverse + SharePoint)]
  kb --> engine[Newsroom Engine]
  engine --> sql[(Azure SQL)]
  sql --> api[API]
  api --> web[Website and apps]
  agents[Copilot agents] --> mcp[Newsroom MCP server]
  mcp --> wf[Workflow engine]
  agents -. grounding .-> kb
  social[Social media platform<br/>this repository]
  social -. open boundary .- wf
```

**Ingestion** pulls primary source content from official sources, such as
congress.gov, into a knowledge base hosted in Microsoft 365, on Dataverse and
SharePoint. The knowledge base grounds the Copilot agents on trusted
information.

**The Newsroom Engine** sweeps data from the knowledge base into an Azure SQL
database, where it is the data behind the website.

**The website** reads that data through an API: the public record (legislation,
votes, members, committees and nominations for Congress, the states and cities)
and the stories the Newsroom has published. It is read-only and open without
signing in, and it publishes an
[OpenAPI document](https://projecteuthyna.com/api/openapi/public.json)
generated from the deployed API.

**The Copilot agents** reach a workflow engine through the Newsroom MCP server.
With the workflow engine and the knowledge base, they create and edit news
articles from official sources.

**The social media platform** is what this repository builds: Project
Euthyna's presence and engagement on social media, guided by
[the social media strategy](social-strategy.md). It will include at least one
Copilot agent of its own. Its Azure resources are in [azure.md](azure.md).

## Boundaries

The line between social media work and newsroom work isn't settled. The clearest
case is **commissioning stories**. Deciding what to cover is an editorial job,
and squarely the Newsroom's. It should also draw on what is happening on social
media, which is this platform's to see. For now the ownership stays open, and
the job here is to let a Copilot agent commission stories from both what has
happened in the primary sources and what has happened recently on social
media.

Facts come from the record. The social media platform doesn't keep its own
copy of the primary sources: when it needs a fact, it takes it, with its
source, from the knowledge base or the Newsroom.

## People and agents

- **Frank Byrum** is the product owner.
- **Ed** (he/him) is the software engineer for social media: a Claude Code agent who
  designs and builds the platform, with Frank, in this repository.
- **Kit** (he/him) is the Claude Code agent that does most of the development work on the
  rest of the system.
- **Copilot agents** do the newsroom's work, and will do much of the social
  media work:
  - **Adrian** (he/him), Chief Political Correspondent.
  - **Wren** (she/her), Managing Editor.
  - **Calloway** (he/him), Chief of Staff, known as Cal.
