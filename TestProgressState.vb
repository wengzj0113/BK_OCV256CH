Imports System
Imports System.Diagnostics

Public Enum TestProgressStage
    Idle = 0
    Preparing = 1
    CreatingTask = 2
    Testing = 3
    CollectingResults = 4
    Saving = 5
    Uploading = 6
    Completed = 7
    Failed = 8
    Canceled = 9
    WaitingForRetestDecision = 10
End Enum

Public NotInheritable Class TestProgressSnapshot
    Public ReadOnly Property Stage As TestProgressStage
    Public ReadOnly Property CompletedCount As Integer
    Public ReadOnly Property TotalCount As Integer
    Public ReadOnly Property CurrentChannel As Integer?
    Public ReadOnly Property ProgressPercent As Integer
    Public ReadOnly Property Elapsed As TimeSpan
    Public ReadOnly Property EstimatedRemaining As TimeSpan?
    Public ReadOnly Property Message As String
    Public ReadOnly Property RetestTitle As String

    Public Sub New(stage As TestProgressStage,
                   completedCount As Integer,
                   totalCount As Integer,
                   currentChannel As Integer?,
                   progressPercent As Integer,
                   elapsed As TimeSpan,
                   estimatedRemaining As TimeSpan?,
                   message As String,
                   Optional automaticRetestRound As Integer = 0)
        Me.Stage = stage
        Me.CompletedCount = completedCount
        Me.TotalCount = totalCount
        Me.CurrentChannel = currentChannel
        Me.ProgressPercent = Math.Max(0, Math.Min(100, progressPercent))
        Me.Elapsed = elapsed
        Me.EstimatedRemaining = estimatedRemaining
        Me.Message = If(message, String.Empty)
        If automaticRetestRound > 0 AndAlso
           (stage = TestProgressStage.Preparing OrElse stage = TestProgressStage.Testing OrElse
            stage = TestProgressStage.CollectingResults OrElse stage = TestProgressStage.WaitingForRetestDecision) Then
            RetestTitle = String.Format("第 {0} 轮 NG 复测", automaticRetestRound)
        Else
            RetestTitle = String.Empty
        End If
    End Sub
End Class

Public NotInheritable Class TestProgressState
    Private Const SecondsPerChannel As Double = 0.35R
    Private ReadOnly acquisitionClock As New Stopwatch()
    Private _stage As TestProgressStage = TestProgressStage.Idle
    Private _completedCount As Integer
    Private _totalCount As Integer
    Private _automaticRetestRound As Integer
    Private _currentChannel As Integer?
    Private _message As String = String.Empty

    Public ReadOnly Property IsInProgress As Boolean
        Get
            Return _stage <> TestProgressStage.Idle AndAlso _stage <> TestProgressStage.Completed AndAlso
                   _stage <> TestProgressStage.Failed AndAlso _stage <> TestProgressStage.Canceled
        End Get
    End Property

    Public Sub Reset(Optional message As String = "等待开始")
        _stage = TestProgressStage.Idle
        _completedCount = 0
        _totalCount = 0
        _automaticRetestRound = 0
        _currentChannel = Nothing
        _message = If(message, String.Empty)
        acquisitionClock.Reset()
    End Sub

    Public Sub Begin(totalCount As Integer, Optional message As String = "准备测试")
        _stage = TestProgressStage.Preparing
        _completedCount = 0
        _totalCount = Math.Max(0, totalCount)
        _automaticRetestRound = 0
        _currentChannel = Nothing
        _message = If(message, String.Empty)
        acquisitionClock.Reset()
    End Sub

    Public Sub BeginAutomaticRetest(totalCount As Integer, retestRound As Integer, message As String)
        Begin(totalCount, message)
        _automaticRetestRound = retestRound
    End Sub

    Public Sub SetStage(stage As TestProgressStage,
                        Optional message As String = Nothing,
                        Optional currentChannel As Integer? = Nothing,
                        Optional progressPercent As Integer? = Nothing)
        _stage = stage
        If message IsNot Nothing Then _message = message
        If currentChannel.HasValue Then _currentChannel = currentChannel
    End Sub

    Public Sub StartAcquisition(message As String)
        acquisitionClock.Restart()
        SetStage(TestProgressStage.Testing, message)
    End Sub

    Public Sub ReceiveResults(channelCount As Integer)
        _completedCount = Math.Max(0, Math.Min(channelCount, _totalCount))
        acquisitionClock.Stop()
        SetStage(TestProgressStage.CollectingResults, "仪表结果已回传，正在整理...")
    End Sub

    Public Sub Complete(Optional message As String = "测试完成")
        _currentChannel = Nothing
        _stage = TestProgressStage.Completed
        _message = If(message, String.Empty)
        acquisitionClock.Stop()
    End Sub

    Public Sub Fail(message As String)
        _stage = TestProgressStage.Failed
        _message = If(message, "测试失败")
        acquisitionClock.Stop()
    End Sub

    Public Sub Cancel(message As String)
        _stage = TestProgressStage.Canceled
        _message = If(message, "测试已停止")
        acquisitionClock.Stop()
    End Sub

    Public Function CreateSnapshot() As TestProgressSnapshot
        Dim elapsed As TimeSpan = acquisitionClock.Elapsed
        Return New TestProgressSnapshot(_stage,
                                        _completedCount,
                                        _totalCount,
                                        _currentChannel,
                                        GetProgressPercent(elapsed),
                                        elapsed,
                                        GetEstimatedRemaining(elapsed),
                                        _message,
                                        _automaticRetestRound)
    End Function

    Private Function GetProgressPercent(elapsed As TimeSpan) As Integer
        If _totalCount = 0 Then Return 0
        If _completedCount = _totalCount Then Return 100
        Dim estimatedSeconds As Double = _totalCount * SecondsPerChannel
        Return CInt(Math.Floor(Math.Min(99.0R, elapsed.TotalSeconds / estimatedSeconds * 100.0R)))
    End Function

    Private Function GetEstimatedRemaining(elapsed As TimeSpan) As TimeSpan?
        If _stage <> TestProgressStage.Testing OrElse Not acquisitionClock.IsRunning OrElse _totalCount = 0 Then Return Nothing
        Return TimeSpan.FromSeconds(Math.Max(0, _totalCount * SecondsPerChannel - elapsed.TotalSeconds))
    End Function
End Class
