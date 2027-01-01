# The workflows of the app where a missing rule loses data or misleads the person.
# What is not here, and why: README.md. Rules about the board itself: daqifi-core.
model "DAQiFi app"

persona Experimenter
persona Assistant

context Board
context Recording
context Assistant Access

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

storyline "Switch an output at an alarm" after "Record a session" {
  slice "Switch Output" {
    translation Alarm Watch
    command Switch Output note "slices/switch-output.md" {
      output
      level
      cause
    }
    oneof {
      event Output Switched @Board {
        output
        level
        cause
      }
      event Output Not Switched @Board {
        output
        reason assigned
      }
    }
  }

  slice "Show Alarm Output" {
    view Alarm Output State from "Output Switched", "Output Not Switched" note "slices/switch-output.md" {
      output
      level
      cause
      reason
    }
    ui Alarm List @Experimenter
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

storyline "Log to the SD card" after "Connect a board" {
  slice "Start Card Log" {
    ui REC Switch @Experimenter
    command Start Card Log note "slices/start-card-log.md" {
      boards
      channels
      rate
    }
    oneof {
      event Card Log Started @Board {
        boards
        channels
        rate
      }
      event Card Log Refused @Board {
        reason assigned
      }
    }
  }

  slice "Show Card Log" {
    view Card Log State from "Card Log Started", "Card Log Refused" note "slices/start-card-log.md" {
      boards
      channels
      rate
      reason
    }
    ui Live Graph @Experimenter
  }

  slice "Notice Card Log Ended" {
    translation Card Log Watch
    command Report Card Log End note "slices/start-card-log.md" {
      cause
    }
    event Card Log Ended Early @Board {
      cause
    }
  }

  slice "Stop Card Log" {
    ui REC Switch @Experimenter
    command Stop Card Log note "slices/start-card-log.md"
    oneof {
      event Card Log Ended @Board {
        "length at most" assigned
      }
      event Card Log End Not Confirmed @Board {
        reason assigned
      }
    }
  }

  slice "Show Card Log Result" {
    view Card Log Result from "Card Log Ended", "Card Log Ended Early", "Card Log End Not Confirmed" note "slices/start-card-log.md" {
      "length at most"
      cause
      reason
    }
    ui Card Log Notice @Experimenter
  }
}

storyline "Update the firmware" after "Connect a board" {
  slice "Update Firmware" {
    ui Update Question @Experimenter
    command Update Firmware note "slices/update-firmware.md" {
      board
      version
    }
    oneof {
      event Update Refused @Board {
        reason assigned
      }
      event Firmware Installed @Board {
        "reported version" assigned
        "erased settings" assigned
      }
      event Update Failed @Board {
        reason assigned
        "what is on the board" assigned
      }
    }
  }

  slice "Show Update Result" {
    view Update Result from "Update Refused", "Firmware Installed", "Update Failed" note "slices/update-firmware.md" {
      "reported version"
      "erased settings"
      reason
      "what is on the board"
      "next step" derived
    }
    ui Update Result Dialog @Experimenter
  }
}

storyline "Let an assistant work" after "Record a session" {
  slice "Connect Assistant" {
    ui Assistant Program @Assistant
    command Connect Assistant note "slices/connect-assistant.md" {
      name
    }
    oneof {
      event Assistant Connected @Assistant Access {
        name
      }
      event Assistant Refused @Assistant Access {
        reason assigned
      }
    }
  }

  slice "Show Assistant" {
    view Assistant State from "Assistant Connected", "Assistant Refused" note "slices/connect-assistant.md" {
      name
      reason
    }
    ui Assistant Bar @Experimenter
  }

  slice "Ask For Work" {
    ui Assistant Program @Assistant
    command Ask For Work note "slices/connect-assistant.md" {
      steps
      limits
    }
    oneof {
      event Work Asked @Assistant Access {
        steps
        limits
        "needs a yes" assigned
      }
      event Work Refused @Assistant Access {
        reason assigned
      }
    }
  }

  slice "Show Assistant Question" {
    view Assistant Question from "Work Asked" note "slices/connect-assistant.md" {
      steps
      limits
      "needs a yes"
    }
    ui Assistant Question Card @Experimenter
  }

  slice "Answer Assistant" {
    ui Assistant Question Card @Experimenter
    command Answer Assistant note "slices/connect-assistant.md" {
      answer
    }
    oneof {
      event Work Allowed @Assistant Access {
        answer
      }
      event Work Declined @Assistant Access {
        answer
      }
    }
  }

  slice "Show Allowed Work" {
    view Allowed Work from "Work Asked", "Work Allowed" note "slices/connect-assistant.md" {
      steps
      limits
    }
  }

  slice "Do Assistant Work" {
    processor Assistant Worker from "Allowed Work"
    command Do Work note "slices/connect-assistant.md" {
      steps
      limits
    }
    oneof {
      event Work Done @Assistant Access {
        recording assigned
        result assigned
      }
      event Work Failed @Assistant Access {
        reason assigned
        "outputs that can be on" assigned
      }
    }
  }

  slice "Show Work Result" {
    view Work Result from "Work Refused", "Work Declined", "Work Done", "Work Failed" note "slices/connect-assistant.md" {
      recording
      result
      reason
      "outputs that can be on"
    }
    ui Assistant Program @Assistant
  }

  slice "Stop Assistant" {
    ui Assistant Bar @Experimenter
    command Stop Assistant note "slices/connect-assistant.md"
    event Assistant Stopped @Assistant Access {
      "outputs that can be on" assigned
    }
  }

  slice "Show Assistant End" {
    view Assistant End from "Assistant Stopped" note "slices/connect-assistant.md" {
      "outputs that can be on"
    }
    ui Assistant Bar @Experimenter
  }
}
