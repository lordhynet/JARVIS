-- ADR 0073: content-free counts for the restore drill. Every restore-counts.sql value plus the privacy, Forge and marker tables.
SELECT json_build_object(
    'Migrations', (SELECT count(*) FROM "__EFMigrationsHistory"),
    'Sessions', (SELECT count(*) FROM "Sessions"),
    'LearningRows', (SELECT count(*) FROM "RuntimeLearningRows"),
    'TrainingRows', (SELECT count(*) FROM "RuntimeTrainingRows"),
    'GeneratedPracticeQuestions', (SELECT count(*) FROM "GeneratedPracticeQuestions"),
    'LearningControl', (SELECT count(*) FROM "RuntimeLearningState" WHERE "Id"=1),
    'AudioSingleton', (SELECT count(*) FROM "RuntimeAudioState" WHERE "Id"=1),
    'VoiceTurns', (SELECT count(*) FROM "RuntimeVoiceTurns"),
    'TravelRoutes', (SELECT count(*) FROM "TravelRoutes"),
    'PrivacyControls', (SELECT count(*) FROM "PrivacyControls"),
    'PrivacyEpoch', (SELECT "Epoch" FROM "PrivacyControls" WHERE "Id"=1),
    'ForgeProgrammes', (SELECT count(*) FROM "ForgeProgrammes"),
    'ForgeCheckIns', (SELECT count(*) FROM "ForgeCheckIns"),
    'ForgeCapacity', (SELECT count(*) FROM "ForgeCapacity"),
    'ProtectedMarkers', (SELECT count(*) FROM "ProtectedMarkers"));
