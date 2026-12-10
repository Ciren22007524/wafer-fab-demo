"""批次訊號的格式（不需要 broker）。格式見 contracts/lot-signals.md。"""
import json

import pytest

import fabbus


def test_builds_the_generic_format_and_drops_empty_fields():
    signal = fabbus.lot_signal("FDC", kind="FDC_ALARM", action="HOLD_LOT", reason_code="FDC_OOC", lot_id="LOT-1",
                               equipment_id="ETCH-DEMO-01", summary="PM1 …", source_event_id="f1", at="T")
    assert signal == {"signalId": "f1", "source": "FDC", "kind": "FDC_ALARM", "action": "HOLD_LOT", "reasonCode": "FDC_OOC",
                      "lotId": "LOT-1", "equipmentId": "ETCH-DEMO-01", "summary": "PM1 …", "sourceEventId": "f1", "at": "T"}
    generated = fabbus.lot_signal("FDC", kind="K", action="RECORD", reason_code="FDC_OOC", lot_id="L", equipment_id=None,
                                  summary="x" * 600)
    assert len(generated["signalId"]) == 36 and len(generated["summary"]) == fabbus.MAX_SUMMARY and "sourceEventId" not in generated


@pytest.mark.parametrize("change", [{"action": "PAUSE"}, {"reason_code": "fdc_ooc"}, {"reason_code": "X"}, {"lot_id": ""}])
def test_rejects_what_mes_would_reject(change):
    arguments = {"kind": "K", "action": "HOLD_LOT", "reason_code": "FDC_OOC", "lot_id": "L", "equipment_id": None, "summary": "",
                 **change}
    with pytest.raises(ValueError):
        fabbus.lot_signal("FDC", **arguments)


def test_without_rabbitmq_it_goes_to_the_mqtt_topic():
    sent = []

    class Client:
        def publish(self, topic, payload, qos):
            sent.append((topic, json.loads(payload), qos))

    signal = fabbus.lot_signal("R2R", kind="R2R_ALARM", action="HOLD_LOT", reason_code="R2R_OOS", lot_id="L",
                               equipment_id="E", summary="s", source_event_id="r1")
    fabbus.send_lot_signal(signal, mqtt_client=Client())
    assert sent == [("fab/mes/r2r/lot-signal", signal, 1)]
    assert fabbus.send_lot_signal(signal) is None


@pytest.mark.parametrize("value, digits, text", [
    (45.0, None, "45"), (30.14, None, "30.14"), (-2, None, "-2"), (463.2, 3, "463.2"), (50.0, 3, "50"),
    (51.20349, 3, "51.203"), (-0.0001, 3, "0"),
])
def test_number_formatting_matches_the_old_mes_summaries(value, digits, text):
    assert fabbus.number(value, digits) == text
