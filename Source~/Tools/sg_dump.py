"""Shader Graph (.shadergraph) -> 읽기 쉬운 텍스트: 프로퍼티 / 키워드 / 노드 (슬롯 기본값) / 연결 / 타깃 설정.

커스텀 셰이더 (Shaders/Custom/<이름>.hlsl) 로 옮길 때 그래프의 계산을 확인하는 용도.
usage: python -I sg_dump.py <그래프.shadergraph> > out.txt
"""
import json, sys, re, io
path = sys.argv[1]
txt = io.open(path, encoding="utf-8").read()
objs = []
dec = json.JSONDecoder()
i = 0
while i < len(txt):
    while i < len(txt) and txt[i] in " \r\n\t": i += 1
    if i >= len(txt): break
    o, j = dec.raw_decode(txt, i)
    objs.append(o); i = j
byid = {o.get("m_ObjectId"): o for o in objs}
graph = objs[0]
print("== properties")
for p in graph.get("m_Properties", []):
    o = byid[p["m_Id"]]
    print("  ", o["m_Type"].split(".")[-1], o.get("m_Name"), "ref=", o.get("m_OverrideReferenceName") or o.get("m_DefaultReferenceName"), "val=", json.dumps(o.get("m_Value"))[:120])
print("== keywords")
for p in graph.get("m_Keywords", []):
    o = byid[p["m_Id"]]; print("  ", o.get("m_Name"), o.get("m_DefaultReferenceName"), o.get("m_OverrideReferenceName"))
slotname = {}
nodes = {}
for o in objs:
    if "m_Slots" in o:
        nodes[o["m_ObjectId"]] = o
def nname(o):
    t = o["m_Type"].split(".")[-1]
    extra = ""
    if t == "PropertyNode": extra = " <" + str(byid[o["m_Property"]["m_Id"]].get("m_Name")) + ">"
    if t == "BlockNode": extra = " <" + o.get("m_SerializedDescriptor","") + ">"
    if t == "SubGraphNode": extra = " <" + o.get("m_SerializedSubGraph","")[:120].replace("\n"," ") + ">"
    if t == "CustomFunctionNode": extra = " <" + o.get("m_FunctionName","") + " | " + o.get("m_FunctionBody","")[:300].replace("\n"," ") + ">"
    for k in ("m_Space","m_Conversion","m_Channel","m_OutputChannel","m_BlendMode","m_TextureType","m_NormalMapSpace","_maskInput","m_Mask","convertedMask","m_Mode","m_KeywordId"):
        if k in o: extra += " %s=%s" % (k, json.dumps(o[k])[:80])
    return "%s#%s%s" % (t, o["m_ObjectId"][:6], extra)
def slots(o):
    r = {}
    for s in o["m_Slots"]:
        so = byid[s["m_Id"]]
        r[so["m_Id"]] = so
    return r
print("== nodes")
for nid, o in nodes.items():
    print(" ", nname(o))
    for sid, so in slots(o).items():
        v = so.get("m_Value", so.get("m_DefaultValue"))
        print("      slot", sid, "out" if so.get("m_SlotType") == 1 else "in ", so.get("m_DisplayName"), "val=", json.dumps(v)[:90] if v is not None else "")
print("== edges")
for e in graph["m_Edges"]:
    o = e["m_OutputSlot"]; i_ = e["m_InputSlot"]
    on = nodes[o["m_Node"]["m_Id"]]; inn = nodes[i_["m_Node"]["m_Id"]]
    print("  %s.%s[%s] -> %s.%s[%s]" % (nname(on)[:60], o["m_SlotId"], slots(on)[o["m_SlotId"]].get("m_DisplayName"), nname(inn)[:70], i_["m_SlotId"], slots(inn)[i_["m_SlotId"]].get("m_DisplayName")))
print("== targets")
for o in objs:
    t = o["m_Type"]
    if "Target" in t or "SubTarget" in t:
        print("  ", t, {k: v for k, v in o.items() if k.startswith("m_") and not isinstance(v, (list, dict))})
