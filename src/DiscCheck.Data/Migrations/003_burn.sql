-- v2 Requirement 16.1: Write_Offset dei drive e archivio dei Burn_Job con il layout effettivamente scritto.
-- Solo aggiunte: i dati esistenti non cambiano (Requirement 16.2).
ALTER TABLE drives ADD COLUMN write_offset INTEGER NULL CHECK (write_offset BETWEEN -5000 AND 5000);

CREATE TABLE burn_jobs (
  id INTEGER PRIMARY KEY, project_hash TEXT NOT NULL, project_name TEXT,
  drive_id INTEGER NOT NULL REFERENCES drives(id), media_id TEXT, manufacturer TEXT,
  write_speed_kbps INTEGER NOT NULL, test_write INTEGER NOT NULL CHECK (test_write IN (0, 1)),
  started_at TEXT NOT NULL, ended_at TEXT,
  status TEXT NOT NULL CHECK (status IN ('COMPLETED','FAILED','CANCELLED')), error TEXT,
  verification_id INTEGER REFERENCES verifications(id), scan_id INTEGER REFERENCES scans(id),
  outcome TEXT CHECK (outcome IN ('READY','REVIEW','DISCARD')));

CREATE TABLE burn_tracks (
  burn_job_id INTEGER NOT NULL REFERENCES burn_jobs(id) ON DELETE CASCADE, track_no INTEGER NOT NULL,
  start_lba INTEGER NOT NULL, length_frames INTEGER NOT NULL, index_lbas TEXT NOT NULL, isrc TEXT, flags INTEGER NOT NULL,
  PRIMARY KEY (burn_job_id, track_no));

CREATE INDEX ix_burn_jobs_drive_media ON burn_jobs(drive_id, manufacturer, write_speed_kbps);
