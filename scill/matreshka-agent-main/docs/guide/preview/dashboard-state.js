window.MATRESHKA_RUN_STATE = {
  "runId": "training-catalog",
  "title": "Каталог мастер-классов",
  "locale": "ru",
  "scenario": "NEW_PROJECT",
  "mode": "assisted",
  "profile": "balanced",
  "complexityTier": "standard",
  "deliveryStatus": "IN_PROGRESS",
  "runRigor": "STANDARD",
  "rigorDegradations": [],
  "g2EvidenceClass": "B",
  "stageOrder": [
    "source",
    "g1",
    "spec",
    "g2",
    "plan",
    "implementation",
    "review",
    "technical",
    "g4",
    "finish"
  ],
  "stateIntegrity": {
    "status": "PASS",
    "findingsCount": 0,
    "lastSyncedAt": "2026-12-07T14:36:28Z",
    "snapshotUpdatedAt": "2026-12-07T14:36:28Z",
    "normalizations": [],
    "allowedConcurrentStagePairs": [],
    "source": "sync_run_state.py"
  },
  "authority": {
    "localWrites": true,
    "designDocWrite": true,
    "prototypeWrite": false,
    "gitHistory": false,
    "gitRemote": false,
    "network": false,
    "secrets": false,
    "remoteSystems": false,
    "deploy": false,
    "browserInteraction": true,
    "localProcess": true,
    "portBind": false,
    "dependencyInstall": false,
    "testDataMutation": false,
    "destructiveTestSetup": false
  },
  "timing": {
    "status": "OBSERVED",
    "startedAt": "2026-12-07T13:00:00+00:00",
    "finishedAt": null,
    "elapsedSeconds": null,
    "implementationSeconds": null,
    "source": null
  },
  "usage": {
    "status": "PARTIAL",
    "totalTokens": null,
    "observedTokens": 5400,
    "inputTokens": null,
    "outputTokens": null,
    "reasoningTokens": null,
    "cachedTokens": null,
    "turnsUsed": 0,
    "source": "fixture"
  },
  "contextOptimizer": {
    "snapshotId": null,
    "capturedAt": null,
    "status": "UNAVAILABLE",
    "health": "UNKNOWN",
    "healthBasis": "UNKNOWN",
    "runtimeMeasurement": {
      "status": "UNKNOWN",
      "value": null,
      "unit": "unknown",
      "type": "UNKNOWN",
      "source": null,
      "semantics": "UNKNOWN"
    },
    "staticContext": {
      "value": 0,
      "unit": "bytes",
      "fileCount": 0
    },
    "staticRisk": "UNKNOWN",
    "topFindings": [],
    "recommendations": [],
    "projectMap": {
      "state": "UNKNOWN",
      "pressure": "UNKNOWN",
      "files": 0,
      "areas": 0,
      "reason": null
    },
    "trigger": {
      "mode": "MANUAL",
      "reason": null,
      "automatic": false,
      "nextCheck": null
    },
    "ledger": {
      "changeCount": 0,
      "pendingVerification": 0,
      "rollbackRecommended": 0,
      "latestDecision": null
    },
    "approvalRequired": false,
    "source": null
  },
  "intelligence": {
    "topologyStatus": "NOT_APPLICABLE",
    "areaCount": 0,
    "affectedAreas": [],
    "currentArea": null,
    "interfacesTotal": 0,
    "interfacesFrozen": 0,
    "interfaceStatus": "NOT_APPLICABLE",
    "runtimeStatus": "NOT_APPLICABLE",
    "runtimeServices": 0,
    "docsStatus": "PENDING",
    "specialist": null,
    "contextGuarantee": "NOT_APPLICABLE"
  },
  "design": {
    "relevant": false,
    "status": "DESIGN_NOT_APPLICABLE",
    "contractPath": null,
    "identity": null,
    "direction": null,
    "prototypeStatus": "NOT_APPLICABLE",
    "contextGuarantee": "NOT_APPLICABLE",
    "reviewStatus": "NOT_APPLICABLE",
    "visualStatus": "NOT_APPLICABLE",
    "driftStatus": "DESIGN_NOT_APPLICABLE",
    "screensChecked": 0,
    "evidenceCount": 0,
    "blockedReason": null
  },
  "skillUpdate": {
    "status": "UNKNOWN"
  },
  "stageActivity": [
    {
      "stageId": "spec",
      "observedTokens": 1400,
      "skills": [
        {
          "name": "specifying-software-work",
          "uses": 1,
          "title": "Подготовка спецификации"
        }
      ]
    },
    {
      "stageId": "plan",
      "observedTokens": 800,
      "skills": [
        {
          "name": "planning-software-work",
          "uses": 1,
          "title": "Планирование разработки"
        }
      ]
    },
    {
      "stageId": "implementation",
      "observedTokens": 3200,
      "skills": [
        {
          "name": "implementing-with-tests",
          "uses": 1,
          "title": "Разработка с тестами"
        }
      ]
    }
  ],
  "stages": [
    {
      "id": "source",
      "status": "PASS",
      "startedAt": "2026-12-07T13:00:00+00:00",
      "finishedAt": "2026-12-07T13:02:00+00:00"
    },
    {
      "id": "g1",
      "status": "PASS",
      "startedAt": "2026-12-07T13:02:00+00:00",
      "finishedAt": "2026-12-07T13:04:00+00:00"
    },
    {
      "id": "spec",
      "status": "PASS",
      "startedAt": "2026-12-07T13:04:00+00:00",
      "finishedAt": "2026-12-07T13:06:00+00:00"
    },
    {
      "id": "g2",
      "status": "PASS",
      "startedAt": "2026-12-07T13:06:00+00:00",
      "finishedAt": "2026-12-07T13:08:00+00:00"
    },
    {
      "id": "plan",
      "status": "PASS",
      "startedAt": "2026-12-07T13:08:00+00:00",
      "finishedAt": "2026-12-07T13:10:00+00:00"
    },
    {
      "id": "implementation",
      "status": "ACTIVE",
      "startedAt": "2026-12-07T13:10:00+00:00",
      "finishedAt": null
    },
    {
      "id": "review",
      "status": "PENDING",
      "startedAt": null,
      "finishedAt": null
    },
    {
      "id": "technical",
      "status": "PENDING",
      "startedAt": null,
      "finishedAt": null
    },
    {
      "id": "g4",
      "status": "PENDING",
      "startedAt": null,
      "finishedAt": null
    },
    {
      "id": "finish",
      "status": "PENDING",
      "startedAt": null,
      "finishedAt": null
    }
  ],
  "tasks": [
    {
      "id": "T-01",
      "title": "Карточки мастер-классов",
      "titleEn": "Workshop cards",
      "status": "PASS"
    },
    {
      "id": "T-02",
      "title": "Фильтр по темам",
      "titleEn": "Filter by topic",
      "status": "ACTIVE"
    },
    {
      "id": "T-03",
      "title": "Проверка на телефоне",
      "titleEn": "Mobile check",
      "status": "PENDING"
    }
  ],
  "requirements": {
    "total": 3,
    "verified": 1,
    "implemented": 1,
    "placeholder": 0,
    "deferred": 0,
    "dropped": 0,
    "items": [
      {
        "title": "Показывать карточки мастер-классов",
        "titleEn": "Show workshop cards",
        "status": "VERIFIED"
      },
      {
        "title": "Фильтровать по теме",
        "titleEn": "Filter by topic",
        "status": "IN_PROGRESS"
      },
      {
        "title": "Открывать каталог на телефоне",
        "titleEn": "Open the catalog on a phone",
        "status": "PENDING"
      }
    ]
  },
  "security": {
    "required": 2,
    "proved": 1,
    "blocked": 0
  },
  "tests": {
    "passed": 3,
    "failed": 0,
    "skipped": 0,
    "status": "PARTIAL"
  },
  "browser": {
    "relevant": false,
    "framework": null,
    "mode": "NOT_APPLICABLE",
    "isolatedContext": "NOT_APPLICABLE",
    "e2eStatus": "NOT_APPLICABLE",
    "e2ePassed": 0,
    "e2eFailed": 0,
    "e2eSkipped": 0,
    "g4Status": "NOT_APPLICABLE",
    "consoleFindings": 0,
    "networkFindings": 0,
    "evidenceCount": 0,
    "blockedReason": null
  },
  "verification": "PENDING",
  "blindAcceptance": "PENDING",
  "lastVerifiedCheckpoint": "Каталог открывается, карточки отображаются",
  "clarifications": null,
  "waitingForUser": null,
  "nextAction": "Проверить фильтр на телефоне",
  "updatedAt": "2026-12-07T13:14:00+00:00",
  "titleEn": "Workshop catalog",
  "nextActionEn": "Check the filter on a phone",
  "lastVerifiedCheckpointEn": "The catalog opens and cards are visible"
};
