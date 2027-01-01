package main

import (
	"encoding/json"
	"strings"
)

type toolFailure struct {
	Kind        string            `json:"kind"`
	Tool        string            `json:"tool"`
	Reason      string            `json:"reason"`
	Suggestions []string          `json:"suggestions"`
	Detail      string            `json:"detail,omitempty"`
	Reservation *unityLeaseStatus `json:"reservation,omitempty"`
	CallID      string            `json:"callId,omitempty"`    // ledger id of the call (#37)
	CallState   string            `json:"callState,omitempty"` // its state when this reply was written
}

func effectiveToolName(tool string, arguments json.RawMessage) string {
	if tool == "ExecuteUnityTool" {
		var envelope struct {
			Name string `json:"name"`
		}
		if err := json.Unmarshal(arguments, &envelope); err == nil && envelope.Name != "" {
			return envelope.Name
		}
	}
	return tool
}

func interruptedCallHint(target, callID string) string {
	const ready = "When the same Editor is ready (GetUnityConnectionStatus(waitSeconds:30)), "
	switch {
	case strings.EqualFold(target, "ApplyScriptChanges"):
		return ready + "check the verdict with ExecuteUnityTool(name:'ApplyScriptChanges', arguments:{resumeId:'" +
			callID + "'}). Do not start another import."
	case strings.EqualFold(target, "RunEditorScriptAsync"):
		return ready + "check ExecuteUnityTool(name:'GetJobResult', arguments:{jobId:'" +
			callID + "'}). Verify the job's state before running the script again."
	case target == "GetToolCallResult" || target == "GetJobResult":
		return ready + "repeat the result lookup with the original ID."
	}
	return ""
}

func protocolToolFailure(tool string, res callResult) toolFailure {
	reason := res.Reason
	if reason == "" {
		reason = res.Error
	}
	suggestion := "Check Unity's state and Console before retrying."
	switch res.ErrCode {
	case -32601:
		suggestion = "Find the correct tool with SearchUnityTool."
	case -32602:
		suggestion = "Check the required arguments and their types with DescribeUnityTool."
	case -32002:
		suggestion = "Inspect editor and dialog state with GetEditorState and AnswerModalDialog with dryRun=true."
	case -32001:
		suggestion = "Read the outcome with GetToolCallResult(callId) before retrying; the call is not retried automatically."
	case errCodeInterrupted:
		suggestion = "Check GetUnityConnectionStatus and verify whether the original operation completed before retrying."
		if res.Suggestion != "" {
			suggestion = res.Suggestion
		}
	case errCodeLeaseConflict:
		suggestion = "Check GetUnityLeaseStatus. Supply your current credential or wait for the reservation and outstanding calls to finish."
	}
	reason, _, _ = strings.Cut(reason, "\n")
	suggestions := []string{suggestion}
	if matches, ok := strings.CutPrefix(res.Data, "Did you mean: "); ok {
		for _, name := range strings.Split(matches, ",") {
			suggestions = append(suggestions, strings.TrimSpace(name))
		}
	}
	return toolFailure{Kind: "json_rpc", Tool: tool, Reason: strings.TrimSpace(reason), Suggestions: suggestions, Detail: res.Data, Reservation: res.LeaseStatus,
		CallID: res.CallID, CallState: res.CallState}
}
