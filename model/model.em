# The workflows of the app where a missing rule loses data or misleads the person.
# What is not here, and why: README.md. Rules about the board itself: daqifi-core.
model "DAQiFi app"

persona Experimenter

context Board
context Recording

storyline "Connect a board" {
  slice "Connect Board" {
    ui Device List @Experimenter
    command Connect Board note "slices/connect-board.md" {
      board
      "may end other work"
    }
    oneof {
      event Board Connected @Board {
        board
        settings assigned
      }
      event Connection Refused @Board {
        board
        reason assigned
      }
    }
  }

  slice "Show Connection" {
    view Connection State from "Board Connected", "Connection Refused" note "slices/connect-board.md" {
      board
      settings
      reason
      "next step" derived
    }
    ui Device State @Experimenter
  }

  slice "Notice Lost Connection" {
    translation Connection Watch
    command Close Lost Connection note "slices/connect-board.md" {
      board
      cause
    }
    event Connection Lost @Board {
      board
      cause
    }
  }

  slice "Show Boards To Get Back" {
    view Boards To Get Back from "Connection Lost" note "slices/connect-board.md" {
      board
      cause
    }
  }

  slice "Get Board Back" {
    processor Reconnector from "Boards To Get Back"
    command Reconnect Board note "slices/connect-board.md" {
      board
    }
    oneof {
      event Connection Rebuilt @Board {
        board
        settings assigned
      }
      event Reconnect Ended @Board {
        board
        reason assigned
      }
    }
  }

  slice "Connection State after a loss" {
    view Connection State again from "Connection Lost", "Connection Rebuilt", "Reconnect Ended"
    ui Device State @Experimenter
  }
}

storyline "Record a session" after "Connect a board" {
  slice "Start Recording" {
    ui REC Switch @Experimenter
    command Start Recording note "slices/record-session.md" {
      boards
      channels
      rate
    }
    oneof {
      event Recording Started @Recording {
        boards
        channels
        rate
        "boards left out" assigned
      }
      event Recording Refused @Recording {
        reason assigned
      }
    }
  }

  slice "Store Samples" {
    translation Board Stream
    command Store Samples note "slices/record-session.md" {
      board
      frames
    }
    oneof {
      event Samples Stored @Recording {
        board
        frames
      }
      event Samples Kept Waiting @Recording {
        board
        reason assigned
      }
    }
  }

  slice "Show Recording" {
    view Recording State from "Recording Started", "Recording Refused", "Samples Stored", "Samples Kept Waiting" note "slices/record-session.md" {
      boards
      channels
      "boards left out"
      reason
      "samples that wait" derived
    }
    ui Live Graph @Experimenter
  }

  slice "Notice Silent Board" {
    translation Stream Watch
    command Report Silent Board note "slices/record-session.md" {
      board
    }
    event Stream Went Quiet @Board {
      board
    }
  }

  slice "Notice Board Left" {
    translation Board Watch
    command Take Board Out note "slices/record-session.md" {
      board
      cause
    }
    event Board Left Recording @Recording {
      board
      cause
    }
  }

  slice "Notice Full Disk" {
    translation Disk Watch
    command Report Disk Space note "slices/record-session.md" {
      "free space"
    }
    event Disk Almost Full @Recording {
      "free space"
    }
  }

  slice "Recording State while it runs" {
    view Recording State again from "Stream Went Quiet", "Board Left Recording"
    ui Live Graph @Experimenter
  }

  slice "Show Recordings To End" {
    view Recordings To End from "Recording Started", "Board Left Recording", "Disk Almost Full" note "slices/record-session.md" {
      "boards left" derived
      cause derived
    }
  }

  slice "End Cut Recording" {
    processor Recording Guard from "Recordings To End"
    command End Cut Recording note "slices/record-session.md" {
      cause
    }
    event Recording Ended @Recording {
      cause
    }
  }

  slice "Stop Recording" {
    ui REC Switch @Experimenter
    command Stop Recording note "slices/record-session.md" {
      cause
    }
    event Recording Ended @Recording
  }

  slice "Show Samples To Save" {
    view Samples To Save from "Recording Ended" note "slices/record-session.md" {
      cause
    }
  }

  slice "Save Last Samples" {
    processor Sample Writer from "Samples To Save"
    command Save Last Samples note "slices/record-session.md"
    oneof {
      event Recording Saved @Recording {
        "samples kept" assigned
      }
      event Save Not Confirmed @Recording {
        reason assigned
      }
    }
  }

  slice "Show Saved Recording" {
    view Logged Data from "Recording Saved", "Save Not Confirmed" note "slices/record-session.md" {
      "samples kept"
      reason
    }
    ui Logged Data @Experimenter
  }
}

storyline "Import a log from the SD card" after "Record a session" {
  slice "Import Log" {
    ui Log List @Experimenter
    command Import Log note "slices/import-log.md" {
      logs
    }
    oneof {
      event Log Imported @Recording {
        "samples kept" assigned
        assumptions assigned
      }
      event Log Imported In Part @Recording {
        "samples kept" assigned
        "left out" assigned
        assumptions assigned
      }
      event Import Refused Or Failed @Recording {
        reason assigned
      }
    }
  }

  slice "Show Import Result" {
    view Import Result from "Log Imported", "Log Imported In Part", "Import Refused Or Failed" note "slices/import-log.md" {
      "samples kept"
      "left out"
      assumptions
      reason
    }
    ui Import Notice @Experimenter
  }

  slice "Logged Data after an import" {
    view Logged Data again from "Log Imported", "Log Imported In Part"
    ui Logged Data @Experimenter
  }
}
