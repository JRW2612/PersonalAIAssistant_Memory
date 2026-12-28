# User authentication and authorization demo

This walkthrough demonstrates the API's JWT flow and role checks. Authentication answers **who is making the request**; authorization answers **whether that identity may perform the requested action**.

## Important limitation

`POST /api/v1/auth/login` is a demonstration endpoint, not a real credential check. It accepts a caller-supplied user ID, tenant ID, and role, then signs those values into a JWT. Anyone who can reach it can therefore claim `Admin`. Do not expose this endpoint or use its tokens as proof of identity in production. Production login must validate credentials or delegate to a trusted identity provider, and roles must come from a trusted source.

## Start the API

From the repository root, set a local signing key and start the API. Use a long random value and keep it out of source control.

```powershell
$env:Jwt__SecretKey = 'replace-with-a-long-random-local-development-secret'
dotnet run --project .\PersonalAIAssistant.Memory.Api
```

The API normally listens on the URL printed at startup. The examples below use `http://localhost:5000`; change `$baseUrl` to match your output.

## 1. Anonymous request is rejected

The memories controller requires an authenticated user. Call it without a token:

```powershell
$baseUrl = 'http://localhost:5000'
Invoke-WebRequest -Uri "$baseUrl/api/v1/memories/search?query=demo" -SkipHttpErrorCheck
```

Expected result: **401 Unauthorized**. No valid identity was presented.

## 2. Sign in and call an authenticated endpoint

Ask the demo login endpoint for a regular user token:

```powershell
$login = Invoke-RestMethod -Method Post -Uri "$baseUrl/api/v1/auth/login" `
  -ContentType 'application/json' `
  -Body '{"userId":"demo-alice","tenantId":"demo","role":"User"}'
$userToken = $login.token
```

Now repeat the request with that bearer token:

```powershell
Invoke-RestMethod -Uri "$baseUrl/api/v1/memories/search?query=demo" `
  -Headers @{ Authorization = "Bearer $userToken" }
```

The JWT establishes the caller's identity (`demo-alice`) and carries role and tenant claims. A valid token passes authentication; the request can then reach the endpoint's normal application logic.

## 3. Authenticated user without the required role is forbidden

The dead-letter replay endpoint requires `Admin`, `Administrator`, or `ComplianceAuditor`. First call it using the regular user's valid token:

```powershell
Invoke-WebRequest -Method Post -Uri "$baseUrl/api/v1/admin/dlq/replay" `
  -Headers @{ Authorization = "Bearer $userToken" } `
  -SkipHttpErrorCheck
```

Expected result: **403 Forbidden**. The token authenticated successfully, but its `User` role is not allowed to replay dead letters. (The action may require a request body in addition to authorization; the authorization result is the point of this step.)

## 4. Show a role-authorized request

For demonstration only, request a token with an allowed role and retry the same protected operation:

```powershell
$adminLogin = Invoke-RestMethod -Method Post -Uri "$baseUrl/api/v1/auth/login" `
  -ContentType 'application/json' `
  -Body '{"userId":"demo-admin","tenantId":"demo","role":"Admin"}'
$adminToken = $adminLogin.token

Invoke-WebRequest -Method Post -Uri "$baseUrl/api/v1/admin/dlq/replay" `
  -Headers @{ Authorization = "Bearer $adminToken" } `
  -SkipHttpErrorCheck
```

With authorization satisfied, the response may be **400** for a missing/invalid replay payload or **404** if the requested item does not exist. Those responses mean the request passed the authentication and role checks and reached the action. Supply the replay endpoint's expected payload and an existing item to exercise its successful path.

## What the statuses demonstrate

| Result | Meaning |
| --- | --- |
| `401 Unauthorized` | No valid authenticated identity was supplied. |
| `403 Forbidden` | The identity was authenticated, but lacks a required role. |
| `2xx` or an action-level `4xx` | Authentication and authorization passed; the endpoint handled the request. |

Relevant implementation: `AuthController` creates the demo JWT, `Program.cs` validates its signature/issuer/audience and requires authentication by default, and `DlqReplayController` restricts replay to specific roles.
