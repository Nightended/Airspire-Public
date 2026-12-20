extends Node

# The host owns these test scripts. No game method or scene is instantiated.
signal observed(identity, value)
@export var marker: int
var sequence := ""
var received := []

func _enter_tree():
    sequence += "E"

func _ready():
    sequence += "R"
    observed.emit(get_instance_id(), marker)

func _exit_tree():
    sequence += "X"

func _receive(identity, value):
    received.append([identity, value])

func verify(bases, adapter: Callable):
    if bases != "Label,RichTextLabel,Node,Control,Control,Control,Control":
        return "BASE MISMATCH"
    var identities = {}
    for cycle in range(2):
        for kind in bases.split(","):
            var child = ClassDB.instantiate(kind)
            if not child:
                return "CREATE " + kind
            if child is Control:
                child.visible = false
            child.set_script(get_script())
            if child.get_script() != get_script() or child.get_class() != kind:
                child.free()
                return "ATTACH " + kind
            var identity = child.get_instance_id()
            var key = identities.size() + 1
            child.set("marker", key)
            child.connect("observed", _receive)
            add_child(child)
            var ok = child.is_inside_tree() and child.get("marker") == key and received.size() == key
            var compiled = ok and adapter.is_valid() and adapter.call(child,key)
            remove_child(child)
            ok = ok and child.get("sequence") == "ERX" and received[-1] == [identity, key]
            child.free()
            if not compiled:
                return "ADAPTER " + kind
            if not ok or is_instance_id_valid(identity) or identities.has(identity) or received.size() != key:
                return "LIFE " + kind
            identities[identity] = true
    return "HOST 7/7 x2   ERX 14   ADAPTER 14"
