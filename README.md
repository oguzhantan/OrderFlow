# OrderFlow

## Project Overview

OrderFlow is a production-oriented order and payment processing system under development. It serves as a hands-on backend engineering project and a GitHub portfolio that documents how the system evolves from a single ASP.NET Core Web API.

## Project Objectives

- Model how orders and payments change state.
- Explore how to handle failed requests and prevent duplicate payments.
- Document the problems behind architectural decisions and verify their effects.

## Current Development Status

**Initial API setup.** The API serves a temporary weather forecast sample and generates an OpenAPI document in Development. Order processing, payments, and persistent storage are still planned.

## Technology Stack

| Component | Current implementation |
| --- | --- |
| Language and platform | C# on .NET 10 LTS |
| HTTP API | ASP.NET Core controllers hosted by Kestrel |
| API documentation | Microsoft.AspNetCore.OpenApi |

## Current Architecture

A single application handles both routes. The controller generates sample data in memory for each request.

```mermaid
flowchart LR
    Client --> API["OrderFlow.Api"]
    API -->|GET /weatherforecast| Controller["WeatherForecastController"]
    API -->|GET /openapi/v1.json| Spec["OpenAPI document (Development only)"]
```

## Repository Structure

```text
OrderFlow/
├── .gitignore
├── AGENTS.md
├── global.json
├── OrderFlow.slnx
├── README.md
└── src/
    └── OrderFlow.Api/
        ├── Controllers/
        │   └── WeatherForecastController.cs
        ├── Properties/
        │   └── launchSettings.json
        ├── appsettings.Development.json
        ├── appsettings.json
        ├── OrderFlow.Api.csproj
        ├── OrderFlow.Api.http
        ├── Program.cs
        └── WeatherForecast.cs
```

## Prerequisites

- .NET SDK `10.0.405` or a later stable patch in the `10.0.4xx` feature band, as specified in [global.json](global.json).
- A trusted ASP.NET Core development certificate for local HTTPS requests.
- Optional IDE: Visual Studio 2026.

## Getting Started

Run these commands from the repository root.

```sh
dotnet --version
dotnet restore OrderFlow.slnx
dotnet build OrderFlow.slnx --no-restore
dotnet run --project src/OrderFlow.Api/OrderFlow.Api.csproj --launch-profile https --no-build
```

The [HTTPS profile](src/OrderFlow.Api/Properties/launchSettings.json) starts the API in Development at `https://localhost:7008` and `http://localhost:5276`. HTTP requests redirect to HTTPS.

Open the [sample endpoint](https://localhost:7008/weatherforecast) in a browser or run the following commands in a second terminal.

```sh
curl https://localhost:7008/weatherforecast
curl https://localhost:7008/openapi/v1.json
```

Press `Ctrl+C` in the server terminal to stop the API.

## Available API Endpoints

| Method | Path | Response |
| --- | --- | --- |
| GET | `/weatherforecast` | A JSON array of five randomly generated forecasts |
| GET | `/openapi/v1.json` | The OpenAPI document in JSON format, available only in Development |

## Development Roadmap

Planned work includes the following milestones.

- Introduce the first order endpoint and remove the WeatherForecast sample.
- Persist orders using Entity Framework Core and SQL Server.
- Implement payment processing and define how to handle retries.
- Add unit and integration tests for order and payment workflows.
- Provide a local development environment with Docker and Docker Compose.

## AI-Assisted Development

The developer uses OpenAI Codex for planning, project scaffolding, and command-line verification. The developer makes technical decisions, reviews the code, and manually verifies application behavior and debugging in Visual Studio.
